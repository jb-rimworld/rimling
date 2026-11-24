using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;
using Verse.AI;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // manage_prisoners: the prisoner tab (interaction modes), the bed "for prisoners/colonists/slaves" gizmo and the
    // right-click "Capture" order for downed enemies. MAIN THREAD.
    [RimlingToolProvider]
    public static class PrisonerTools
    {
        static readonly string[] Actions = { "list", "set_mode", "prison_beds", "capture" };
        static readonly string[] RiskyModes = { "Execution", "Bloodfeed", "HemogenFarm" };

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "manage_prisoners",
                ReadActions = new HashSet<string> { "list" },
                Category = Category,
                Description = "Prisoners on the current map. list: prisoners/slaves (resistance, will, recruitable, mode, bed, guilty, mood), prison beds, capturable downed enemies. " +
                              "set_mode: prisoner interaction mode (defName or label: AttemptRecruit, ReduceResistance, Enslave, Convert, ReduceWill, Release, MaintainOnly...; " +
                              "Execution/Bloodfeed/HemogenFarm need acknowledge_risk). prison_beds: mark built beds for prisoners/colonists/slaves. " +
                              "capture: a colonist carries a downed enemy to a free prison bed. Tips: a prison is an enclosed room with a door and a prison bed (table/chair help); " +
                              "usually recruit skilled pawns, enslave or release the rest; releasing improves relations with their faction; unwaveringly loyal pawns can't be recruited. Undoable.",
                ParametersSchema = Schema.Object()
                    .Prop("action", Schema.Enum("What to do.", Actions), true)
                    .Prop("pawns", Schema.Array(Schema.Ref("Prisoner (set_mode) or downed enemy (capture), or \"all\" for every prisoner"), "Targets.", 40))
                    .Prop("mode", Schema.String("set_mode: interaction mode defName or label."))
                    .Prop("enabled", Schema.Boolean("set_mode, extra (checkbox) modes like HemogenFarm/Interrogate: true = on (default), false = off."))
                    .Prop("acknowledge_risk", Schema.Boolean("Required for Execution, Bloodfeed, HemogenFarm and for capturing non-hostile pawns."))
                    .Prop("beds", Schema.Array(Schema.Ref("Bed"), "prison_beds: specific beds.", 40))
                    .Prop("rect", Schema.Rect("prison_beds: all beds in this area."))
                    .Prop("for", Schema.Enum("prison_beds: who the beds are for.", "prisoners", "colonists", "slaves"))
                    .Prop("by", Schema.Ref("capture: the colonist who does it (default: nearest capable colonist)"))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => PreviewAll(a),
                Execute = (ctx, a) => Run(a)
            });
        }

        static string ActionOf(JsonValue a) => (a.GetString("action") ?? "").Trim().ToLowerInvariant();

        static string PreviewAll(JsonValue a)
        {
            switch (ActionOf(a))
            {
                case "list": return Tx("PreviewPrisonersList");
                case "set_mode": { var err = PlanMode(a, out var p); return PreviewOrProblem(err, () => Tx(p.enable ? "PreviewPrisonerMode" : "PreviewPrisonerModeOff", JoinLimited(p.pawns.Select(x => Label(x)).ToList(), 6), Strip(p.mode.LabelCap))); }
                case "prison_beds": { var err = PlanBeds(a, out var p); return PreviewOrProblem(err, () => Tx("PreviewPrisonBeds", p.beds.Count, Tx("BedFor_" + p.forKey))); }
                case "capture": { var err = PlanCapture(a, out var p); return PreviewOrProblem(err, () => Tx("PreviewCapture", JoinLimited(p.orders.Select(o => Label(o.victim)).ToList(), 6))); }
            }
            return Problem("action must be one of: " + string.Join(", ", Actions));
        }

        static ToolResult Run(JsonValue a)
        {
            switch (ActionOf(a))
            {
                case "list": return List();
                case "set_mode": return SetMode(a);
                case "prison_beds": return SetBeds(a);
                case "capture": return Capture(a);
            }
            return Invalid("action must be one of: " + string.Join(", ", Actions) + ".");
        }

        // ============================ list ============================
        static PrisonerInteractionModeDef ExclusiveMode(Pawn p)
        {
#if RW15_OR_NEWER
            return p.guest?.ExclusiveInteractionMode;
#else
            return p.guest?.interactionMode;
#endif
        }

        static List<PrisonerInteractionModeDef> EnabledExtraModes(Pawn p)
        {
            var res = new List<PrisonerInteractionModeDef>();
#if RW15_OR_NEWER
            if (p.guest == null) return res;
            foreach (var d in DefDatabase<PrisonerInteractionModeDef>.AllDefs)
                if (d.isNonExclusiveInteraction && p.guest.IsInteractionEnabled(d)) res.Add(d);
#endif
            return res;
        }

        static bool IsExtraMode(PrisonerInteractionModeDef d)
        {
#if RW15_OR_NEWER
            return d.isNonExclusiveInteraction;
#else
            return false;
#endif
        }

        static JsonValue PrisonerJson(Pawn p, bool slave)
        {
            var o = JsonValue.NewObject().Set("id", p.thingIDNumber).Set("name", Label(p));
            try { if (p.Faction != null) o.Set("faction", Strip(p.Faction.Name)); } catch { }
            try { o.Set("health", Pct(p.health.summaryHealth.SummaryHealthPercent)); } catch { }
            if (p.Downed) o.Set("downed", true);
            try { if (p.needs?.mood != null) o.Set("mood", Pct(p.needs.mood.CurLevelPercentage)); } catch { }
            try { if (p.guilt != null && p.guilt.IsGuilty) o.Set("guilty", true); } catch { }
            if (p.guest != null)
            {
                if (!slave)
                {
                    if (p.guest.resistance >= 0f) o.Set("resistance", F1(p.guest.resistance));
                    if (ModsConfig.IdeologyActive && p.guest.will >= 0f) o.Set("will", F1(p.guest.will));
                    try { if (!p.guest.Recruitable) o.Set("recruitable", false).Set("note", "unwaveringly loyal"); } catch { }
                    var m = ExclusiveMode(p);
                    if (m != null) o.Set("mode", m.defName);
                    var extra = EnabledExtraModes(p);
                    if (extra.Count > 0) o["extraModes"] = StrArray(extra.Select(d => d.defName));
                    try { if (ModsConfig.IdeologyActive && p.Ideo != null) o.Set("ideo", Strip(p.Ideo.name)); } catch { }
                }
                else
                {
                    try { var sup = p.needs?.TryGetNeed<Need_Suppression>(); if (sup != null) o.Set("suppression", Pct(sup.CurLevelPercentage)); } catch { }
                    try { if (p.guest.slaveInteractionMode != null) o.Set("slaveMode", p.guest.slaveInteractionMode.defName); } catch { }
                }
            }
            try
            {
                var bed = p.CurrentBed() ?? p.ownership?.OwnedBed;
                if (!slave) o.Set("inPrisonBed", bed != null && bed.ForPrisoners);
            }
            catch { }
            return o;
        }

        static List<Pawn> Capturable(Map map)
        {
            var res = new List<Pawn>();
            foreach (var p in map.mapPawns.AllPawnsSpawned.ToList())
                if (CaptureProblem(p, map) == null && (p.Faction == null || p.HostileTo(Faction.OfPlayer))) res.Add(p);
            return res;
        }

        static ToolResult List()
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            var data = JsonValue.NewObject();
            var prisoners = map.mapPawns.PrisonersOfColonySpawned.ToList();
            var arr = JsonValue.NewArray();
            int used = 0;
            foreach (var p in prisoners) if (!AddWithBudget(arr, PrisonerJson(p, false), ref used, 6000)) break;
            data["prisoners"] = arr;
            var slaves = ModsConfig.IdeologyActive ? map.mapPawns.SlavesOfColonySpawned.ToList() : new List<Pawn>();
            if (slaves.Count > 0)
            {
                var sarr = JsonValue.NewArray();
                foreach (var p in slaves) if (!AddWithBudget(sarr, PrisonerJson(p, true), ref used, 7500)) break;
                data["slaves"] = sarr;
            }
            var beds = map.listerBuildings.allBuildingsColonist.OfType<Building_Bed>().Where(b => b.ForPrisoners).ToList();
            var barr = JsonValue.NewArray();
            int freeSlots = 0;
            foreach (var b in beds.Take(30))
            {
                var o = JsonValue.NewObject().Set("id", b.thingIDNumber).Set("pos", Pos(b.Position));
                var owners = b.OwnersForReading;
                if (owners != null && owners.Count > 0) o["owners"] = StrArray(owners.Select(x => Label(x)));
                int free = Math.Max(0, b.SleepingSlotsCount - (owners?.Count ?? 0));
                freeSlots += free;
                o.Set("free", free);
                if (b.Medical) o.Set("medical", true);
                barr.Add(o);
            }
            data["prisonBeds"] = barr;
            var cap = Capturable(map);
            if (cap.Count > 0) data["capturable"] = StrArray(cap.Take(10).Select(Refs.Describe));

            var text = prisoners.Count + " prisoner(s)" + (slaves.Count > 0 ? ", " + slaves.Count + " slave(s)" : "") + ", " + beds.Count + " prison bed(s) (" + freeSlots + " free).";
            if (beds.Count == 0) text += " Warning: no bed is marked for prisoners - build an enclosed room with a door and a bed, then use prison_beds.";
            else if (freeSlots == 0) text += " Warning: no free prison bed for new captives.";
            if (cap.Count > 0) text += " " + cap.Count + " downed enemy pawn(s) can be captured (action capture).";
            return ToolResult.Success(text, data);
        }

        // ============================ set_mode ============================
        sealed class ModePlan { public List<Pawn> pawns = new List<Pawn>(); public PrisonerInteractionModeDef mode; public bool enable = true; }

        static string Norm(string s) => (s ?? "").ToLowerInvariant().Replace(" ", "").Replace("_", "").Replace("-", "");

        static PrisonerInteractionModeDef FindMode(string q)
        {
            var n = Norm(q);
            if (n.Length == 0) return null;
            switch (n)
            {
                case "none": case "nointeraction": case "maintain": case "maintainonly": case "noone":
                    return DefDatabase<PrisonerInteractionModeDef>.GetNamedSilentFail("MaintainOnly") ?? DefDatabase<PrisonerInteractionModeDef>.GetNamedSilentFail("NoInteraction");
                case "recruit": n = "attemptrecruit"; break;
                case "resistance": n = "reduceresistance"; break;
                case "will": n = "reducewill"; break;
                case "execute": n = "execution"; break;
                case "hemogen": n = "hemogenfarm"; break;
                case "enslavement": n = "enslave"; break;
                case "conversion": n = "convert"; break;
            }
            var all = DefDatabase<PrisonerInteractionModeDef>.AllDefsListForReading;
            return all.FirstOrDefault(d => Norm(d.defName) == n) ?? all.FirstOrDefault(d => Norm(d.label) == n)
                   ?? all.FirstOrDefault(d => n.Length >= 4 && Norm(d.label).Contains(n));
        }

        // 1.5+ deprecates HasGene in favour of HasActiveGene (same question for this use).
        static bool HasGeneNow(Pawn p, GeneDef g)
        {
#if RW15_OR_NEWER
            return p.genes.HasActiveGene(g);
#else
            return p.genes.HasGene(g);
#endif
        }

        // Mirrors ITab_Pawn_Visitor's CanUsePrisonerInteractionMode (which modes the prisoner tab shows).
        static bool CanUse(Pawn p, PrisonerInteractionModeDef m)
        {
            try
            {
                if (!p.guest.Recruitable && m.hideIfNotRecruitable) return false;
                if (p.IsWildMan() && !m.allowOnWildMan) return false;
                if (m.hideIfNoBloodfeeders && p.MapHeld != null && !(ModsConfig.BiotechActive && p.MapHeld.mapPawns.FreeColonistsAndPrisonersSpawned.Any(x => x.IsBloodfeeder()))) return false;
                if (m.hideOnHemogenicPawns && ModsConfig.BiotechActive && p.genes != null && HasGeneNow(p, GeneDefOf.Hemogenic)) return false;
                if (!m.allowInClassicIdeoMode && Find.IdeoManager.classicMode) return false;
#if RW15_OR_NEWER
                if (ModsConfig.AnomalyActive)
                {
                    if (m.hideIfNotStudiableAsPrisoner && !Studiable(p)) return false;
                    if (m.hideIfGrayFleshNotAppeared && !Find.Anomaly.hasSeenGrayFlesh) return false;
                }
#endif
                return true;
            }
            catch (Exception e) { LogOnce("prisoner mode check", e); return true; }
        }

#if RW15_OR_NEWER
        static bool Studiable(Pawn p)
        {
            var comp = p.GetComp<CompStudiable>();
            if (comp == null || !comp.EverStudiable()) return false;
            return p.kindDef.studiableAsPrisoner && !p.everLostEgo;
        }
#endif

        static IEnumerable<PrisonerInteractionModeDef> ValidModes(Pawn p) =>
            DefDatabase<PrisonerInteractionModeDef>.AllDefs.Where(m => CanUse(p, m)).OrderBy(m => m.listOrder);

        static string ModeList(Pawn p) => string.Join(", ", ValidModes(p).Select(m => m.defName + (IsExtraMode(m) ? " (extra, on/off)" : "")));

        static ToolResult PlanMode(JsonValue a, out ModePlan plan)
        {
            plan = new ModePlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            var pawnArg = a["pawns"] ?? a["pawn"];
            if (Items(pawnArg).Count == 0) return Invalid("pawns (prisoner ids/names or \"all\") are required.");
            bool all = HasAll(pawnArg);
            if (all) plan.pawns.AddRange(map.mapPawns.PrisonersOfColonySpawned);
            var refs = new Refs(map);
            foreach (var it in Items(pawnArg))
            {
                if (string.Equals(it.AsString()?.Trim(), "all", StringComparison.OrdinalIgnoreCase)) continue;
                if (!refs.TryPawn(it, out var p, out var perr)) return NotFound(perr);
                if (!p.IsPrisonerOfColony) return Invalid(Label(p) + " is not a prisoner of the colony (" + PawnInfo.Status(p) + ").");
                if (!plan.pawns.Contains(p)) plan.pawns.Add(p);
            }
            if (plan.pawns.Count == 0) return NotFound("There are no prisoners on this map.");
            var q = a.GetString("mode");
            if (string.IsNullOrEmpty(q)) return Invalid("mode is required. Valid modes for " + Label(plan.pawns[0]) + ": " + ModeList(plan.pawns[0]) + ".");
            plan.mode = FindMode(q);
            if (plan.mode == null) return NotFound("Unknown prisoner mode '" + q + "'. Valid modes for " + Label(plan.pawns[0]) + ": " + ModeList(plan.pawns[0]) + ".");
            plan.enable = !a.Has("enabled") || a.GetBool("enabled");
            if (!plan.enable && !IsExtraMode(plan.mode)) return Invalid(plan.mode.defName + " is a main mode; choose another mode instead of enabled=false (MaintainOnly/NoInteraction = no interaction).");
            if (plan.enable && RiskyModes.Contains(plan.mode.defName) && !a.GetBool("acknowledge_risk"))
                return Invalid(plan.mode.defName + " hurts colonists' mood (and may anger the prisoner's faction or kill the prisoner). Repeat with acknowledge_risk=true if the player really wants that.");
            var skipped = new List<Pawn>();
            foreach (var p in plan.pawns.ToList())
            {
                if (CanUse(p, plan.mode)) continue;
                if (!all || plan.pawns.Count == 1) return Invalid(plan.mode.defName + " is not possible for " + Label(p) + ". Valid modes: " + ModeList(p) + ".");
                plan.pawns.Remove(p);
            }
            if (plan.pawns.Count == 0) return Invalid(plan.mode.defName + " is not possible for any prisoner here.");
            return null;
        }

        sealed class ModeMemo { public Pawn p; public PrisonerInteractionModeDef exclusive; public List<PrisonerInteractionModeDef> extra; public Ideo ideo; }

        static void ApplyMode(Pawn p, PrisonerInteractionModeDef mode, bool enable)
        {
#if RW15_OR_NEWER
            if (mode.isNonExclusiveInteraction) p.guest.ToggleNonExclusiveInteraction(mode, enable);
            else p.guest.SetExclusiveInteraction(mode);
#else
            p.guest.interactionMode = mode;
#endif
            if (enable && mode.defName == "Convert" && ModsConfig.IdeologyActive && p.guest.ideoForConversion == null)
                p.guest.ideoForConversion = Faction.OfPlayer.ideos?.PrimaryIdeo;
        }

        static void SyncHemogenBill(Pawn p)
        {
            try
            {
                if (!ModsConfig.BiotechActive) return;
                var farm = DefDatabase<PrisonerInteractionModeDef>.GetNamedSilentFail("HemogenFarm");
                var recipe = DefDatabase<RecipeDef>.GetNamedSilentFail("ExtractHemogenPack");
                if (farm == null || recipe == null || p.BillStack == null) return;
                bool on = ExclusiveMode(p) == farm || EnabledExtraModes(p).Contains(farm);
                var bill = p.BillStack.Bills.FirstOrDefault(x => x.recipe == recipe);
                if (!on && bill != null) p.BillStack.Bills.Remove(bill);
#if RW15_OR_NEWER
                else if (on && bill == null && SanguophageUtility.CanSafelyBeQueuedForHemogenExtraction(p))
                    HealthCardUtility.CreateSurgeryBill(p, recipe, null, null, false);
#endif
            }
            catch (Exception e) { LogOnce("hemogen bill", e); }
        }

        static ToolResult SetMode(JsonValue a)
        {
            var err = PlanMode(a, out var plan);
            if (err != null) return err;
            var memos = new List<ModeMemo>();
            foreach (var p in plan.pawns)
            {
                memos.Add(new ModeMemo { p = p, exclusive = ExclusiveMode(p), extra = EnabledExtraModes(p), ideo = p.guest.ideoForConversion });
                ApplyMode(p, plan.mode, plan.enable);
                SyncHemogenBill(p);
            }
            var names = string.Join(", ", plan.pawns.Select(x => Label(x)));
            var r = ToolResult.Success((plan.enable ? "Set " + plan.mode.defName + " for " : "Turned " + plan.mode.defName + " off for ") + names + ".");
            r.WithChange(Tx(plan.enable ? "ChangePrisonerMode" : "ChangePrisonerModeOff", JoinLimited(plan.pawns.Select(x => Label(x)).ToList(), 6), Strip(plan.mode.LabelCap)));
            try
            {
                var map = plan.pawns[0].MapHeld;
                var wardens = map?.mapPawns.FreeColonistsSpawned.Where(c => c.workSettings != null && c.workSettings.WorkIsActive(WorkTypeDefOf.Warden)).ToList() ?? new List<Pawn>();
                if (plan.enable && wardens.Count == 0) r.Text += " Warning: no colonist has the Warden work type enabled.";
                else if (plan.enable && plan.mode.defName == "Execution" && !wardens.Any(c => !c.WorkTagIsDisabled(WorkTags.Violent))) r.Text += " Warning: no warden is capable of violence.";
                if (plan.enable && plan.mode.defName == "AttemptRecruit" && plan.pawns.Any(p => p.guest.resistance > 0f)) r.Text += " Note: recruiting only succeeds once resistance is 0 (wardens reduce it meanwhile).";
                if (plan.enable && plan.mode.defName == "Enslave" && ModsConfig.IdeologyActive && plan.pawns.Any(p => p.guest.will > 0f)) r.Text += " Note: enslaving succeeds once will is 0.";
            }
            catch { }
            r.WithUndo(() =>
            {
                foreach (var m in memos)
                {
                    try
                    {
                        if (m.p == null || m.p.Destroyed || m.p.guest == null || !m.p.IsPrisonerOfColony) continue;
#if RW15_OR_NEWER
                        if (m.exclusive != null) m.p.guest.SetExclusiveInteraction(m.exclusive);
                        foreach (var d in DefDatabase<PrisonerInteractionModeDef>.AllDefs)
                            if (d.isNonExclusiveInteraction) m.p.guest.ToggleNonExclusiveInteraction(d, m.extra.Contains(d));
#else
                        if (m.exclusive != null) m.p.guest.interactionMode = m.exclusive;
#endif
                        m.p.guest.ideoForConversion = m.ideo;
                        SyncHemogenBill(m.p);
                    }
                    catch (Exception e) { LogOnce("undo prisoner mode", e); }
                }
            }, Tx("UndoRestore"));
            return r;
        }

        // ============================ prison_beds ============================
        sealed class BedPlan { public string forKey; public BedOwnerType type; public List<Building_Bed> beds = new List<Building_Bed>(); public List<string> skipped = new List<string>(); }

        static ToolResult PlanBeds(JsonValue a, out BedPlan plan)
        {
            plan = new BedPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            var f = (a.GetString("for") ?? "").Trim().ToLowerInvariant();
            if (f == "prisoner") f = "prisoners";
            if (f == "colonist") f = "colonists";
            if (f == "slave") f = "slaves";
            switch (f)
            {
                case "prisoners": plan.type = BedOwnerType.Prisoner; break;
                case "colonists": plan.type = BedOwnerType.Colonist; break;
                case "slaves":
                    if (!ModsConfig.IdeologyActive) return Invalid("Slave beds need the Ideology DLC.");
                    plan.type = BedOwnerType.Slave; break;
                default: return Invalid("for must be prisoners, colonists or slaves.");
            }
            plan.forKey = f;
            var given = new List<Building_Bed>();
            var refs = new Refs(map);
            foreach (var it in Items(a["beds"] ?? a["things"]))
            {
                if (!refs.TryThing(it, out var t, out var err)) return NotFound(err);
                if (t is Blueprint || t is Frame) return Invalid(Refs.Describe(t) + " is not built yet: beds can only be marked once they are finished.");
                if (!(t is Building_Bed b)) return Invalid(Refs.Describe(t) + " is not a bed.");
                given.Add(b);
            }
            if (a.Has("rect"))
            {
                if (!TryReadRect(a["rect"], map, out var rect, out var rerr)) return Invalid(rerr);
                foreach (var b in map.listerBuildings.allBuildingsColonist.OfType<Building_Bed>())
                    if (rect.Contains(b.Position) && !given.Contains(b)) given.Add(b);
            }
            if (given.Count == 0) return Invalid(a.Has("rect") ? "No finished colony bed in that area." : "Give beds or a rect.");
            var set = new HashSet<Building_Bed>();
            foreach (var b in given)
            {
                if (b.Faction != Faction.OfPlayer || !b.Spawned) { plan.skipped.Add(Label(b) + " (not ours)"); continue; }
                if (!b.def.building.bed_humanlike) { plan.skipped.Add(Label(b) + " (animal bed)"); continue; }
                var room = b.GetRoom();
                if (plan.type == BedOwnerType.Prisoner)
                {
                    if (room == null || !Building_Bed.RoomCanBePrisonCell(room) || room.TouchesMapEdge)
                    { plan.skipped.Add(Label(b) + " at " + CellText(b.Position) + " (not in an enclosed room)"); continue; }
                    // like the gizmo: the whole room becomes a prison
                    foreach (var rb in room.ContainedBeds) if (rb.Faction == Faction.OfPlayer && rb.def.building.bed_humanlike && rb.ForOwnerType != plan.type) set.Add(rb);
                }
                else
                {
                    if (b.ForOwnerType != plan.type) set.Add(b);
                    // like the gizmo: turning a prison bed back makes the rest of that cell normal too
                    if (room != null && b.ForPrisoners && !room.TouchesMapEdge)
                        foreach (var rb in room.ContainedBeds) if (rb.Faction == Faction.OfPlayer && rb.ForPrisoners) set.Add(rb);
                }
            }
            plan.beds = set.ToList();
            if (plan.beds.Count == 0)
                return plan.skipped.Count > 0 ? Invalid("No bed can be changed: " + string.Join("; ", plan.skipped.Take(6)) + ".")
                                              : ToolResult.Fail("invalid_args", "All these beds already are for " + f + ".");
            return null;
        }

        static ToolResult SetBeds(JsonValue a)
        {
            var err = PlanBeds(a, out var plan);
            if (err != null) return err;
            var memo = new List<(Building_Bed bed, BedOwnerType type, List<Pawn> owners)>();
            var changed = new List<Building_Bed>();
            foreach (var b in plan.beds)
            {
                var before = b.ForOwnerType;
                var owners = b.OwnersForReading?.ToList() ?? new List<Pawn>();
                b.ForOwnerType = plan.type;
                if (b.ForOwnerType == before) { plan.skipped.Add(Label(b) + " (can't be changed)"); continue; }
                memo.Add((b, before, owners));
                changed.Add(b);
            }
            if (changed.Count == 0) return Invalid("No bed could be changed: " + string.Join("; ", plan.skipped.Take(6)) + ".");
            var r = ToolResult.Success(changed.Count + " bed(s) are now for " + plan.forKey + ": " + string.Join(", ", changed.Take(8).Select(Refs.Describe)) + ".");
            if (plan.skipped.Count > 0) r.Text += " Skipped: " + string.Join("; ", plan.skipped.Take(6)) + ".";
            if (memo.Any(m => m.owners.Count > 0)) r.Text += " Their previous owners were unassigned.";
            r.WithChange(Tx("ChangePrisonBeds", changed.Count, Tx("BedFor_" + plan.forKey)));
            r.WithUndo(() =>
            {
                foreach (var (bed, type, owners) in memo)
                {
                    try
                    {
                        if (bed == null || bed.Destroyed || !bed.Spawned) continue;
                        bed.ForOwnerType = type;
                        foreach (var o in owners)
                            if (o != null && !o.Dead && o.ownership != null && bed.AnyUnownedSleepingSlot && (o.ownership.OwnedBed == null || o.ownership.OwnedBed == bed))
                                o.ownership.ClaimBedIfNonMedical(bed);
                    }
                    catch (Exception e) { LogOnce("undo bed owner type", e); }
                }
            }, Tx("UndoRestore"));
            return r;
        }

        // ============================ capture ============================
        sealed class CaptureOrder { public Pawn victim; public Pawn capturer; public Building_Bed bed; public Job job; }
        sealed class CapturePlan { public List<CaptureOrder> orders = new List<CaptureOrder>(); }

        // null = can be captured (by someone)
        static string CaptureProblem(Pawn v, Map map)
        {
            if (v == null || v.Dead || !v.Spawned || v.Map != map) return "not on this map";
            if (!v.RaceProps.Humanlike) return "only humanlike pawns can be captured (tame animals instead)";
            if (!v.Downed) return "not downed";
            if (v.Faction == Faction.OfPlayer || v.IsPrisonerOfColony || v.IsSlaveOfColony) return "already belongs to the colony";
            if (v.Position.Fogged(map)) return "not visible";
            if (v.guest == null) return "can't be taken prisoner";
            return null;
        }

        static bool CanCapture(Pawn c, Pawn v)
        {
            try
            {
                if (c == null || c.Dead || c.Downed || !c.Spawned || c.Map != v.Map || c.InMentalState) return false;
                if (c.health?.capacities != null && !c.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation)) return false;
                return c.CanReserveAndReach(v, PathEndMode.OnCell, Danger.Deadly);
            }
            catch { return false; }
        }

        static Building_Bed PrisonBedFor(Pawn v, Pawn c) =>
            RestUtility.FindBedFor(v, c, false, false, GuestStatus.Prisoner) ?? RestUtility.FindBedFor(v, c, false, true, GuestStatus.Prisoner);

        static ToolResult PlanCapture(JsonValue a, out CapturePlan plan)
        {
            plan = new CapturePlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            var refs = new Refs(map);
            var victims = new List<Pawn>();
            var pawnArg = a["pawns"] ?? a["pawn"];
            if (HasAll(pawnArg)) victims.AddRange(Capturable(map));
            foreach (var it in Items(pawnArg))
            {
                if (string.Equals(it.AsString()?.Trim(), "all", StringComparison.OrdinalIgnoreCase)) continue;
                if (!refs.TryPawn(it, out var v, out var perr)) return NotFound(perr);
                var why = CaptureProblem(v, map);
                if (why != null) return Invalid("Can't capture " + Refs.Describe(v) + ": " + why + ".");
                if (!victims.Contains(v)) victims.Add(v);
            }
            if (victims.Count == 0) return NotFound(Items(pawnArg).Count == 0 ? "pawns (downed enemies, or \"all\") are required." : "No downed enemy can be captured right now.");
            bool ack = a.GetBool("acknowledge_risk");
            foreach (var v in victims)
                if (v.Faction != null && !v.Faction.Hidden && !v.HostileTo(Faction.OfPlayer) && !ack)
                    return Invalid(Label(v) + " belongs to " + Strip(v.Faction.Name) + ", which is not hostile: capturing angers that faction. Repeat with acknowledge_risk=true if intended.");

            Pawn forced = null;
            if (a.Has("by"))
            {
                if (!refs.TryPawn(a["by"], out forced, out var berr)) return NotFound(berr);
                if (!forced.IsColonistPlayerControlled) return Invalid(Label(forced) + " is not a colonist you control.");
            }
            var colonists = forced != null ? new List<Pawn> { forced } : map.mapPawns.FreeColonistsSpawned.Where(c => !c.Downed).ToList();
            var busy = new HashSet<Pawn>();
            var bedsTaken = new HashSet<Building_Bed>();
            foreach (var v in victims)
            {
                var cands = colonists.Where(c => CanCapture(c, v)).OrderBy(c => busy.Contains(c) ? 1 : 0).ThenBy(c => c.Position.DistanceToSquared(v.Position)).ToList();
                if (cands.Count == 0) return Invalid("No colonist can reach " + Refs.Describe(v) + (forced != null ? " (" + Label(forced) + " can't)" : "") + ".");
                var c = cands[0];
                var bed = PrisonBedFor(v, c);
                if (bed == null || bedsTaken.Contains(bed) && bed.SleepingSlotsCount <= 1)
                {
                    bed = map.listerBuildings.allBuildingsColonist.OfType<Building_Bed>()
                        .FirstOrDefault(b => b.ForPrisoners && !bedsTaken.Contains(b) && b.AnyUnownedSleepingSlot && c.CanReach(b, PathEndMode.OnCell, Danger.Deadly));
                }
                if (bed == null) return Invalid("No free prison bed for " + Label(v) + ". Mark a bed in an enclosed room for prisoners first (action prison_beds).");
                bedsTaken.Add(bed);
                busy.Add(c);
                plan.orders.Add(new CaptureOrder { victim = v, capturer = c, bed = bed });
            }
            return null;
        }

        static ToolResult Capture(JsonValue a)
        {
            var err = PlanCapture(a, out var plan);
            if (err != null) return err;
            var queued = new HashSet<Pawn>();
            var done = new List<CaptureOrder>();
            foreach (var o in plan.orders)
            {
                var job = JobMaker.MakeJob(JobDefOf.Capture, o.victim, o.bed);
                job.count = 1;
                bool ok = o.capturer.jobs.TryTakeOrderedJob(job, JobTag.Misc, requestQueueing: queued.Contains(o.capturer));
                if (!ok) continue;
                queued.Add(o.capturer);
                o.job = job;
                done.Add(o);
            }
            if (done.Count == 0) return ToolResult.Fail("failed", "The capture order was rejected by the game.");
            var r = ToolResult.Success("Capture ordered: " + string.Join("; ", done.Select(o => Label(o.capturer) + " takes " + Refs.Describe(o.victim) + " to bed " + o.bed.thingIDNumber)) + ".");
            if (done.Count < plan.orders.Count) r.Text += " " + (plan.orders.Count - done.Count) + " order(s) were rejected.";
            r.Text += " Once captured, set their mode with set_mode (they start with no interaction).";
            r.WithChange(Tx("ChangeCapture", JoinLimited(done.Select(o => Label(o.victim)).ToList(), 6)));
            r.WithUndo(() =>
            {
                foreach (var o in done)
                {
                    try
                    {
                        var c = o.capturer;
                        if (c == null || c.Dead || c.jobs == null) continue;
                        if (c.CurJob == o.job) c.jobs.EndCurrentJob(JobCondition.InterruptForced);
                        else
                        {
                            if (c.jobs.jobQueue != null && c.jobs.jobQueue.Contains(o.job)) c.jobs.jobQueue.Extract(o.job);
                        }
                    }
                    catch (Exception e) { LogOnce("undo capture", e); }
                }
            }, Tx("UndoCapture"));
            return r;
        }
    }
}
