using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // manage_animals: the Animals tab (list, allowed area, slaughter/release marks, training, master, following). Undoable.
    // "list" is read-only but lives here to stay under the tool limit (the tool is Mutates=true because of the other actions).
    [RimlingToolProvider]
    public static class AnimalTools
    {
        static readonly string[] Actions = { "list", "set_area", "slaughter", "cancel_slaughter", "release_to_wild", "train", "set_master", "follow" };

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "manage_animals",
                Category = Category,
                Description = "The Animals tab. list: colony animals with sex, age, pregnancy, bond, master, area, marks, training, diet, pen, health. " +
                              "set_area (area), slaughter / release_to_wild / cancel_slaughter (marks; bonded animals need acknowledge_risk), " +
                              "train (trainable + wanted, like the checkboxes), set_master (colonist or \"none\"), follow (follow_drafted/follow_fieldwork). " +
                              "animals: ids/names, a species (\"muffalo\") or \"all\"; gender and count narrow it (count takes the oldest non-bonded, non-pregnant first). " +
                              "Tips: keep a few breeding pairs; before winter slaughter excess males and old animals when feed is short; dogs usually get " +
                              "Obedience+Release, helpers Haul; keep grazers in a pen or animal area away from crops. Taming/hunting: designate.",
                ParametersSchema = Schema.Object()
                    .Prop("action", Schema.Enum("What to do.", Actions), true)
                    .Prop("animals", Schema.Array(Schema.Ref("Animal, species or \"all\""), "Which colony animals (list: optional filter).", 100))
                    .Prop("gender", Schema.Enum("Only this sex.", "male", "female"))
                    .Prop("count", Schema.Integer("At most this many animals (oldest first).", 1, 200))
                    .Prop("area", Schema.String("set_area: area name, \"home\" or \"unrestricted\"."))
                    .Prop("trainable", Schema.String("train: e.g. Obedience, Release, Rescue, Haul (defName or label)."))
                    .Prop("wanted", Schema.Boolean("train: true = train (default), false = stop."))
                    .Prop("master", Schema.Ref("set_master: colonist, or \"none\""))
                    .Prop("follow_drafted", Schema.Boolean("follow: follow the master when drafted."))
                    .Prop("follow_fieldwork", Schema.Boolean("follow: follow the master while hunting/taming."))
                    .Prop("acknowledge_risk", Schema.Boolean("slaughter/release: also bonded animals (the bonded colonist gets a mood penalty)."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                ReadActions = new HashSet<string> { "list" },
                Preview = (ctx, a) => { var err = Plan(a, out var plan); return PreviewOrProblem(err, () => Describe(plan)); },
                Execute = (ctx, a) => Run(ctx, a)
            });
        }

        // ================= helpers =================
        static Pawn BondedTo(Pawn p)
        {
            try { return p.relations?.GetFirstDirectRelationPawn(PawnRelationDefOf.Bond, x => !x.Dead); } catch { return null; }
        }

        static Hediff Pregnancy(Pawn p)
        {
            try { return p.health?.hediffSet?.GetFirstHediffOfDef(HediffDefOf.Pregnant); } catch { return null; }
        }

        static bool Venerated(Pawn p, Map map)
        {
            if (!ModsConfig.IdeologyActive) return false;
            try { return map.mapPawns.FreeColonistsSpawned.Any(c => c.Ideo != null && c.Ideo.IsVeneratedAnimal(p)); } catch { return false; }
        }

        static string Kind(Pawn p) => Strip(p.def?.label ?? p.kindDef?.label ?? "?");

        static IEnumerable<string> SpeciesNames(Pawn p)
        {
            yield return p.def?.label;
            yield return p.def?.defName;
            yield return p.kindDef?.label;
            yield return p.kindDef?.labelPlural;
            if (p.def?.label != null) yield return p.def.label + "s";
        }

        static readonly MethodInfo getSteps = typeof(Pawn_TrainingTracker).GetMethod("GetSteps", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        static readonly MethodInfo setWanted = typeof(Pawn_TrainingTracker).GetMethod("SetWanted", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        static int Steps(Pawn p, TrainableDef td)
        {
            try { return getSteps != null ? (int)getSteps.Invoke(p.training, new object[] { td }) : -1; } catch { return -1; }
        }

        static List<TrainableDef> Trainables()
        {
            try { return TrainableUtility.TrainableDefsInListOrder ?? DefDatabase<TrainableDef>.AllDefsListForReading; }
            catch { return DefDatabase<TrainableDef>.AllDefsListForReading; }
        }

        // ================= plan =================
        sealed class AnimalPlan
        {
            public string action;
            public Map map;
            public List<Pawn> animals = new List<Pawn>();
            public List<string> skipped = new List<string>();
            public List<string> warnings = new List<string>();
            public Area area;
            public TrainableDef td;
            public bool wanted = true;
            public Pawn master;
            public bool? followDrafted, followFieldwork;
            public bool listAll;
        }

        // Resolves animals (ids/names, species, "all"). broad = a species or "all" was used.
        static ToolResult ResolveAnimals(Map map, JsonValue arg, List<Pawn> result, out bool broad)
        {
            broad = false;
            var colony = map.mapPawns.SpawnedColonyAnimals.Where(p => p != null && !p.Dead).ToList();
            var refs = new Refs(map);
            foreach (var it in Items(arg))
            {
                var s = it.AsString()?.Trim();
                if (string.IsNullOrEmpty(s)) continue;
                if (string.Equals(s, "all", StringComparison.OrdinalIgnoreCase))
                {
                    broad = true;
                    foreach (var p in colony) if (!result.Contains(p)) result.Add(p);
                    continue;
                }
                if (!Refs.TryParseId(it, out _, out _))
                {
                    var species = colony.Where(p => SpeciesNames(p).Any(n => n != null && string.Equals(n, s, StringComparison.OrdinalIgnoreCase))).ToList();
                    if (species.Count > 0)
                    {
                        broad = true;
                        foreach (var p in species) if (!result.Contains(p)) result.Add(p);
                        continue;
                    }
                }
                if (!refs.TryPawn(it, out var pawn, out var err)) return NotFound(err + " (Also no colony animal species called '" + s + "'.)");
                if (!pawn.RaceProps.Animal || pawn.Faction != Faction.OfPlayer) return Invalid(Refs.Describe(pawn) + " is not a colony animal (" + PawnInfo.Status(pawn) + ").");
                if (!result.Contains(pawn)) result.Add(pawn);
            }
            return null;
        }

        static ToolResult Plan(JsonValue a, out AnimalPlan plan)
        {
            plan = new AnimalPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.map = map;
            plan.action = a.GetString("action")?.Trim().ToLowerInvariant();
            if (plan.action == "release") plan.action = "release_to_wild";
            if (plan.action == "unmark" || plan.action == "cancel") plan.action = "cancel_slaughter";
            if (Array.IndexOf(Actions, plan.action) < 0) return Invalid("action must be one of: " + string.Join(", ", Actions) + ".");

            var arg = a["animals"] ?? a["animal"] ?? a["pawns"];
            bool broad;
            if (Items(arg).Count == 0)
            {
                if (plan.action != "list") return Invalid("animals is required (ids/names, a species or \"all\").");
                plan.animals.AddRange(map.mapPawns.SpawnedColonyAnimals.Where(p => p != null && !p.Dead));
                plan.listAll = true;
                broad = true;
            }
            else
            {
                var err = ResolveAnimals(map, arg, plan.animals, out broad);
                if (err != null) return err;
                if ((plan.action == "slaughter" || plan.action == "release_to_wild") && HasAll(arg))
                    return Invalid("\"all\" is not allowed for " + plan.action + "; name a species or specific animals.");
            }

            string gender = a.GetString("gender")?.Trim().ToLowerInvariant();
            if (gender == "male" || gender == "m") plan.animals.RemoveAll(p => p.gender != Gender.Male);
            else if (gender == "female" || gender == "f") plan.animals.RemoveAll(p => p.gender != Gender.Female);
            else if (!string.IsNullOrEmpty(gender)) return Invalid("gender must be male or female.");

            if (plan.action == "list") return null;
            if (plan.animals.Count == 0) return NotFound("No matching colony animals on this map.");

            bool ack = a.GetBool("acknowledge_risk");
            switch (plan.action)
            {
                case "set_area":
                {
                    var aerr = PawnSettingsTools.ResolveAllowedArea(map, a.GetString("area"), out plan.area);
                    if (aerr != null) return aerr;
                    Keep(plan, p => PawnSettingsTools.CanRestrict(p, map, out var why) ? null : why);
                    break;
                }
                case "slaughter":
                case "release_to_wild":
                {
                    bool slaughter = plan.action == "slaughter";
                    var des = slaughter ? DesignationDefOf.Slaughter : DesignationDefOf.ReleaseAnimalToWild;
                    Keep(plan, p =>
                    {
                        if (map.designationManager.DesignationOn(p, des) != null) return Label(p) + ": already marked";
                        if (slaughter && p.InAggroMentalState) return Label(p) + ": in an aggressive mental state";
                        if (!slaughter && !p.RaceProps.canReleaseToWild) return Label(p) + ": can't be released to the wild";
                        var bond = BondedTo(p);
                        if (bond != null && !ack) return Label(p) + ": bonded to " + Label(bond) + " (set acknowledge_risk=true to do it anyway)";
                        return null;
                    });
                    ApplyCount(a, plan);
                    foreach (var p in plan.animals)
                    {
                        var bond = BondedTo(p);
                        if (bond != null) plan.warnings.Add(Label(p) + " is bonded to " + Label(bond) + " (mood penalty)");
                        if (Pregnancy(p) != null) plan.warnings.Add(Label(p) + " is pregnant");
                        if (slaughter && Venerated(p, map)) plan.warnings.Add(Kind(p) + " is venerated by your ideoligion (mood penalty)");
                    }
                    break;
                }
                case "cancel_slaughter":
                    Keep(plan, p => map.designationManager.DesignationOn(p, DesignationDefOf.Slaughter) == null &&
                                    map.designationManager.DesignationOn(p, DesignationDefOf.ReleaseAnimalToWild) == null ? Label(p) + ": not marked" : null);
                    ApplyCount(a, plan);
                    break;
                case "train":
                {
                    plan.td = Refs.FindDef<TrainableDef>(a.GetString("trainable"), null, out var terr, "trainable");
                    if (plan.td == null) return NotFound(terr + " Trainables: " + string.Join(", ", Trainables().Select(t => t.defName)) + ".");
                    plan.wanted = a.GetBool("wanted", true);
                    var td = plan.td;
                    bool wanted = plan.wanted;
                    Keep(plan, p =>
                    {
                        if (p.training == null) return Label(p) + ": can't be trained";
                        var rep = p.training.CanAssignToTrain(td, out bool visible);
                        if (!visible || !rep.Accepted) return Label(p) + ": can't learn " + td.label + (string.IsNullOrEmpty(rep.Reason) ? "" : " (" + Strip(rep.Reason) + ")");
                        if (p.training.GetWanted(td) == wanted) return Label(p) + ": already " + (wanted ? "training" : "not training") + " " + td.label;
                        return null;
                    });
                    ApplyCount(a, plan);
                    break;
                }
                case "set_master":
                {
                    string m = a.GetString("master")?.Trim();
                    if (string.IsNullOrEmpty(m)) return Invalid("master is required (a colonist, or \"none\").");
                    if (!(m.Equals("none", StringComparison.OrdinalIgnoreCase) || m.Equals("nobody", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!new Refs(map).TryPawn(a["master"], out plan.master, out var merr)) return NotFound(merr);
                        if (!plan.master.IsColonist) return Invalid(Label(plan.master) + " is not a colonist.");
                    }
                    var master = plan.master;
                    Keep(plan, p =>
                    {
                        if (p.playerSettings == null || p.training == null) return Label(p) + ": can't have a master";
                        if (p.playerSettings.Master == master) return Label(p) + ": already has that master";
                        if (master != null && !p.training.HasLearned(TrainableDefOf.Obedience)) return Label(p) + ": needs Obedience training first";
                        if (master != null && !TrainableUtility.CanBeMaster(master, p, false)) return Label(p) + ": " + Label(master) + " can't be its master (Animals skill too low?)";
                        return null;
                    });
                    break;
                }
                case "follow":
                {
                    if (a.Has("follow_drafted")) plan.followDrafted = a.GetBool("follow_drafted");
                    if (a.Has("follow_fieldwork")) plan.followFieldwork = a.GetBool("follow_fieldwork");
                    if (!plan.followDrafted.HasValue && !plan.followFieldwork.HasValue) return Invalid("follow needs follow_drafted and/or follow_fieldwork.");
                    var fd = plan.followDrafted; var ff = plan.followFieldwork;
                    Keep(plan, p =>
                    {
                        if (p.playerSettings == null) return Label(p) + ": no follow setting";
                        if ((!fd.HasValue || p.playerSettings.followDrafted == fd.Value) && (!ff.HasValue || p.playerSettings.followFieldwork == ff.Value)) return Label(p) + ": already set";
                        return null;
                    });
                    foreach (var p in plan.animals)
                        if (p.playerSettings.Master == null) { plan.warnings.Add("some animals have no master, so following does nothing until you set one"); break; }
                    break;
                }
            }
            if (plan.animals.Count == 0)
                return Invalid("Nothing to do: " + (plan.skipped.Count == 0 ? "no valid animals" : string.Join("; ", plan.skipped.Take(12)) + (plan.skipped.Count > 12 ? "; …" : "")) + ".");
            return null;
        }

        // Keeps the animals for which why(p) is null; the rest go to skipped.
        static void Keep(AnimalPlan plan, Func<Pawn, string> why)
        {
            var keep = new List<Pawn>();
            foreach (var p in plan.animals)
            {
                string w = null;
                try { w = why(p); } catch (Exception e) { w = Label(p) + ": " + e.Message; }
                if (w == null) keep.Add(p); else plan.skipped.Add(w);
            }
            plan.animals = keep;
        }

        static void ApplyCount(JsonValue a, AnimalPlan plan)
        {
            if (!TryGetInt(a, "count", out int n) || n <= 0 || plan.animals.Count <= n) return;
            plan.animals = plan.animals
                .OrderBy(p => BondedTo(p) != null ? 1 : 0)
                .ThenBy(p => Pregnancy(p) != null ? 1 : 0)
                .ThenByDescending(p => p.ageTracker?.AgeBiologicalTicks ?? 0L)
                .Take(n).ToList();
        }

        static string Who(AnimalPlan plan) => JoinLimited(plan.animals.Select(p => Label(p)).ToList(), 5);

        static string Describe(AnimalPlan plan)
        {
            switch (plan.action)
            {
                case "list": return Tx("PreviewAnimalList");
                case "set_area": return Tx("PreviewArea", Who(plan), PawnSettingsTools.AreaLabel(plan.area));
                case "slaughter": return Tx("PreviewAnimalSlaughter", Who(plan));
                case "release_to_wild": return Tx("PreviewAnimalRelease", Who(plan));
                case "cancel_slaughter": return Tx("PreviewAnimalUnmark", Who(plan));
                case "train": return Tx(plan.wanted ? "PreviewAnimalTrain" : "PreviewAnimalUntrain", Who(plan), Label(plan.td));
                case "set_master": return Tx("PreviewAnimalMaster", Who(plan), plan.master != null ? Label(plan.master) : Tx("NoMaster"));
                case "follow": return Tx("PreviewAnimalFollow", Who(plan));
            }
            return plan.action;
        }

        // ================= execute =================
        static ToolResult Run(ToolContext ctx, JsonValue a)
        {
            var err = Plan(a, out var plan);
            if (err != null) return err;
            ToolResult r;
            switch (plan.action)
            {
                case "list": return List(plan);
                case "set_area": r = PawnSettingsTools.ApplyArea(plan.animals, plan.area, ctx); break;
                case "slaughter": r = Mark(plan, DesignationDefOf.Slaughter, DesignationDefOf.ReleaseAnimalToWild); break;
                case "release_to_wild": r = Mark(plan, DesignationDefOf.ReleaseAnimalToWild, DesignationDefOf.Slaughter); break;
                case "cancel_slaughter": r = Unmark(plan); break;
                case "train": r = Train(plan); break;
                case "set_master": r = SetMaster(plan); break;
                case "follow": r = Follow(plan); break;
                default: return Invalid("Unknown action.");
            }
            if (plan.warnings.Count > 0) r.Text += " Warning: " + string.Join("; ", plan.warnings.Distinct()) + ".";
            if (plan.skipped.Count > 0) r.Text += " Skipped: " + string.Join("; ", plan.skipped.Take(10)) + (plan.skipped.Count > 10 ? "; …" : "") + ".";
            return r;
        }

        static ToolResult Mark(AnimalPlan plan, DesignationDef des, DesignationDef conflicting)
        {
            var dm = plan.map.designationManager;
            var map = plan.map;
            var added = new List<Designation>();
            var removed = new List<Pawn>();
            foreach (var p in plan.animals)
            {
                if (p.Destroyed || !p.Spawned || dm.DesignationOn(p, des) != null) continue;
                var old = dm.DesignationOn(p, conflicting);
                if (old != null) { dm.RemoveDesignation(old); removed.Add(p); }
                var d = new Designation(p, des);
                dm.AddDesignation(d);
                added.Add(d);
            }
            bool slaughter = des == DesignationDefOf.Slaughter;
            var names = added.Select(d => Label(d.target.Thing)).ToList();
            var r = ToolResult.Success(added.Count == 0 ? "Nothing new was marked." :
                (slaughter ? "Marked for slaughter: " : "Marked for release to the wild: ") + string.Join(", ", names) + ". A colonist with Handling will do it.");
            if (added.Count > 0) r.WithChange(Tx(slaughter ? "ChangeAnimalSlaughter" : "ChangeAnimalRelease", JoinLimited(names, 6)));
            if (added.Count > 0)
                r.WithUndo(() =>
                {
                    foreach (var d in added)
                        if (dm.AllDesignations.Contains(d)) dm.RemoveDesignation(d);
                    foreach (var p in removed)
                        if (p != null && !p.Destroyed && p.Spawned && p.Map == map && dm.DesignationOn(p, conflicting) == null && dm.DesignationOn(p, des) == null)
                            dm.AddDesignation(new Designation(p, conflicting));
                }, Tx("UndoDesignate"));
            return r;
        }

        static ToolResult Unmark(AnimalPlan plan)
        {
            var dm = plan.map.designationManager;
            var map = plan.map;
            var removed = new List<(Pawn p, DesignationDef def)>();
            foreach (var p in plan.animals)
                foreach (var def in new[] { DesignationDefOf.Slaughter, DesignationDefOf.ReleaseAnimalToWild })
                {
                    var d = dm.DesignationOn(p, def);
                    if (d == null) continue;
                    dm.RemoveDesignation(d);
                    removed.Add((p, def));
                }
            var names = removed.Select(x => Label(x.p)).Distinct().ToList();
            var r = ToolResult.Success(removed.Count == 0 ? "Nothing was marked." : "Removed slaughter/release marks from " + string.Join(", ", names) + ".");
            if (removed.Count > 0)
            {
                r.WithChange(Tx("ChangeAnimalUnmark", JoinLimited(names, 6)));
                r.WithUndo(() =>
                {
                    foreach (var (p, def) in removed)
                        if (p != null && !p.Destroyed && p.Spawned && p.Map == map && dm.DesignationOn(p, def) == null)
                            dm.AddDesignation(new Designation(p, def));
                }, Tx("UndoRestore"));
            }
            return r;
        }

        static ToolResult Train(AnimalPlan plan)
        {
            var all = Trainables();
            var snaps = new List<(Pawn p, Dictionary<TrainableDef, bool> wanted)>();
            foreach (var p in plan.animals)
            {
                var snap = new Dictionary<TrainableDef, bool>();
                foreach (var td in all) { try { snap[td] = p.training.GetWanted(td); } catch { } }
                snaps.Add((p, snap));
                p.training.SetWantedRecursive(plan.td, plan.wanted);
            }
            var names = plan.animals.Select(p => Label(p)).ToList();
            var r = ToolResult.Success((plan.wanted ? "Now training " : "Stopped training ") + plan.td.label + " for " + string.Join(", ", names) +
                                       (plan.wanted ? ". A colonist with Handling trains them over the next days (prerequisites were switched on too)." : "."));
            r.WithChange(Tx(plan.wanted ? "ChangeAnimalTrain" : "ChangeAnimalUntrain", JoinLimited(names, 6), Label(plan.td)));
            r.WithUndo(() =>
            {
                foreach (var (p, snap) in snaps)
                {
                    if (p == null || p.Destroyed || p.training == null) continue;
                    foreach (var kv in snap)
                    {
                        try
                        {
                            if (p.training.GetWanted(kv.Key) == kv.Value) continue;
                            if (setWanted != null) setWanted.Invoke(p.training, new object[] { kv.Key, kv.Value });
                            else p.training.SetWantedRecursive(kv.Key, kv.Value);
                        }
                        catch (Exception e) { LogOnce("undo training", e); }
                    }
                }
            }, Tx("UndoRestore"));
            return r;
        }

        static ToolResult SetMaster(AnimalPlan plan)
        {
            var old = new List<(Pawn p, Pawn m)>();
            foreach (var p in plan.animals)
            {
                old.Add((p, p.playerSettings.Master));
                p.playerSettings.Master = plan.master;
            }
            var names = old.Select(x => Label(x.p)).ToList();
            string ml = plan.master != null ? Label(plan.master) : "nobody";
            var r = ToolResult.Success("Master of " + string.Join(", ", names) + " is now " + ml + ".");
            r.WithChange(Tx("ChangeAnimalMaster", JoinLimited(names, 6), plan.master != null ? Label(plan.master) : Tx("NoMaster")));
            r.WithUndo(() =>
            {
                foreach (var (p, m) in old)
                {
                    if (p == null || p.Destroyed || p.playerSettings == null) continue;
                    if (m != null && (m.Dead || m.Destroyed || p.training == null || !p.training.HasLearned(TrainableDefOf.Obedience) || !TrainableUtility.CanBeMaster(m, p, false))) continue;
                    p.playerSettings.Master = m;
                }
            }, Tx("UndoRestore"));
            return r;
        }

        static ToolResult Follow(AnimalPlan plan)
        {
            var old = new List<(Pawn p, bool fd, bool ff)>();
            foreach (var p in plan.animals)
            {
                old.Add((p, p.playerSettings.followDrafted, p.playerSettings.followFieldwork));
                if (plan.followDrafted.HasValue) p.playerSettings.followDrafted = plan.followDrafted.Value;
                if (plan.followFieldwork.HasValue) p.playerSettings.followFieldwork = plan.followFieldwork.Value;
            }
            var names = old.Select(x => Label(x.p)).ToList();
            var parts = new List<string>();
            if (plan.followDrafted.HasValue) parts.Add("follow when drafted " + (plan.followDrafted.Value ? "on" : "off"));
            if (plan.followFieldwork.HasValue) parts.Add("follow during fieldwork " + (plan.followFieldwork.Value ? "on" : "off"));
            var r = ToolResult.Success(string.Join(", ", parts) + " for " + string.Join(", ", names) + ".");
            r.WithChange(Tx("ChangeAnimalFollow", JoinLimited(names, 6)));
            bool? fdSet = plan.followDrafted, ffSet = plan.followFieldwork;
            r.WithUndo(() =>
            {
                foreach (var (p, fd, ff) in old)
                {
                    if (p == null || p.Destroyed || p.playerSettings == null) continue;
                    if (fdSet.HasValue) p.playerSettings.followDrafted = fd;
                    if (ffSet.HasValue) p.playerSettings.followFieldwork = ff;
                }
            }, Tx("UndoRestore"));
            return r;
        }

        // ================= list =================
        static string Diet(Pawn p)
        {
            try
            {
                var rp = p.RaceProps;
                var parts = new List<string>();
                if (rp.Eats(FoodTypeFlags.Plant)) parts.Add("grazes");
                if (rp.Eats(FoodTypeFlags.Tree)) parts.Add("trees");
                if (rp.Eats(FoodTypeFlags.Meat)) parts.Add("meat");
                if (parts.Count == 0 && rp.Eats(FoodTypeFlags.VegetableOrFruit)) parts.Add("produce");
                return parts.Count == 0 ? null : string.Join("+", parts);
            }
            catch { return null; }
        }

        static JsonValue AnimalJson(Pawn p, Map map)
        {
            var o = JsonValue.NewObject().Set("id", p.thingIDNumber);
            if (p.Name != null) o.Set("name", Strip(p.Name.ToStringShort));
            o.Set("kind", Kind(p));
            o.Set("sex", p.gender == Gender.Male ? "m" : p.gender == Gender.Female ? "f" : "-");
            try { o.Set("age", p.ageTracker.AgeBiologicalYears); o.Set("stage", Strip(p.ageTracker.CurLifeStage?.label ?? "")); } catch { }
            var preg = Pregnancy(p);
            if (preg != null) o.Set("pregnant", Pct(preg.Severity) + "%");
            var bond = BondedTo(p);
            if (bond != null) o.Set("bond", Label(bond));
            var ps = p.playerSettings;
            if (ps != null)
            {
                if (ps.Master != null) o.Set("master", Label(ps.Master));
                if (ps.Master != null && (ps.followDrafted || ps.followFieldwork))
                    o.Set("follow", (ps.followDrafted ? "drafted" : "") + (ps.followDrafted && ps.followFieldwork ? "+" : "") + (ps.followFieldwork ? "fieldwork" : ""));
                var area = PawnSettingsTools.CurrentArea(p);
                if (area != null) o.Set("area", Strip(area.Label));
            }
            var dm = map.designationManager;
            if (dm.DesignationOn(p, DesignationDefOf.Slaughter) != null) o.Set("mark", "slaughter");
            else if (dm.DesignationOn(p, DesignationDefOf.ReleaseAnimalToWild) != null) o.Set("mark", "release");
            if (p.training != null)
            {
                var tr = JsonValue.NewObject();
                foreach (var td in Trainables())
                {
                    try
                    {
                        var rep = p.training.CanAssignToTrain(td, out bool visible);
                        if (!visible) continue;
                        int steps = Steps(p, td);
                        string st = steps >= 0 ? " " + steps + "/" + td.steps : "";
                        string v = p.training.HasLearned(td) ? (p.training.GetWanted(td) ? "learned" : "learned,off")
                            : !rep.Accepted ? "no"
                            : (p.training.GetWanted(td) ? "on" : "off") + st;
                        tr.Set(td.defName, v);
                    }
                    catch { }
                }
                if (tr.Keys.Any()) o["train"] = tr;
            }
            var diet = Diet(p);
            if (diet != null) o.Set("diet", diet);
            try
            {
                if (AnimalPenUtility.NeedsToBeManagedByRope(p))
                {
                    o.Set("penRequired", true);
                    var pen = AnimalPenUtility.GetCurrentPenOf(p, false);
                    o.Set("currentPen", pen != null ? Strip(pen.label ?? "pen") : "none");
                    if (pen != null)
                    {
                        try { o.Set("penEnclosed", !(pen.PenState?.Unenclosed ?? true)).Set("penOutsideAccess", pen.PenState?.HasOutsideAccess ?? false); } catch { }
                    }
                }
                else o.Set("penRequired", false);
                if (p.roping != null && p.roping.IsRoped) o.Set("roped", true);
            }
            catch { }
            var flags = new List<string>();
            try
            {
                float hp = p.health.summaryHealth.SummaryHealthPercent;
                if (hp < 0.999f) o.Set("health", Pct(hp) + "%");
                if (p.Downed) flags.Add("downed");
                if (p.health.HasHediffsNeedingTend()) flags.Add("needs tending");
                if (p.needs?.food != null && p.needs.food.Starving) flags.Add("starving");
                if (p.InMentalState) flags.Add(Strip(p.MentalStateDef?.label ?? "mental state"));
            }
            catch { }
            if (flags.Count > 0) o["flags"] = StrArray(flags);
            return o;
        }

        static ToolResult List(AnimalPlan plan)
        {
            var map = plan.map;
            var animals = plan.animals.OrderBy(p => Kind(p)).ThenBy(p => p.gender).ThenByDescending(p => p.ageTracker?.AgeBiologicalTicks ?? 0L).ToList();
            if (animals.Count == 0) return ToolResult.Success(plan.listAll ? "The colony has no animals on this map." : "No matching colony animals.");
            var arr = JsonValue.NewArray();
            int used = 0;
            foreach (var p in animals)
                if (!AddWithBudget(arr, AnimalJson(p, map), ref used, DataBudget - 1000)) break;
            var summary = animals.GroupBy(Kind).Select(g =>
            {
                int m = g.Count(p => p.gender == Gender.Male), f = g.Count(p => p.gender == Gender.Female);
                int preg = g.Count(p => Pregnancy(p) != null);
                int young = g.Count(p => { try { return p.ageTracker.CurLifeStageIndex < p.RaceProps.lifeStageAges.Count - 1; } catch { return false; } });
                return g.Key + " " + g.Count() + " (" + m + "m/" + f + "f" + (preg > 0 ? ", " + preg + " pregnant" : "") + (young > 0 ? ", " + young + " young" : "") + ")";
            });
            var data = JsonValue.NewObject();
            data["animals"] = arr;
            if (animals.Count > arr.Count) data["notListed"] = StrArray(animals.Skip(arr.Count).Select(p => p.thingIDNumber + " " + Label(p)));
            string text = animals.Count + " colony animals: " + string.Join(", ", summary) + ". train values: on/off steps done/total, learned, no = can't learn.";
            return ToolResult.Success(text, data);
        }
    }
}
