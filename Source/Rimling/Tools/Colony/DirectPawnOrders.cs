using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using Verse;
using Verse.AI;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    [RimlingToolProvider]
    public static class DirectPawnOrders
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef {
                Name = "order_pawn", Category = Category, Tier = ToolTier.Help, Scope = ToolScope.InGame, Mutates = true,
                ReadActions = new HashSet<string> { "status" },
                Description = "Give one pawn a native player job: equip/wear an existing item, rescue a downed friend to a bed, tend, prioritize_work, take ammunition, or CE reload. " +
                    "For equip, with_ammo=true appends a compatible CE ammunition pickup only after equip succeeds; it never creates ammo or edits inventory directly. " +
                    "Accepted means queued, NOT completed. Query status with order_id. No items are created. Examples: {action: equip, pawn: 1163, target: 420}; " +
                    "{action: prioritize_work, pawn: 1163, target: 421, work_type: Construction}; {action: status, order_id: 12}. Cancel only cancels this tracked job; it cannot undo completed work.",
                ParametersSchema = Schema.Object()
                    .Prop("action", Schema.Enum("Order", "equip", "wear", "rescue", "tend", "prioritize_work", "take", "reload", "status", "cancel"), true)
                    .Prop("pawn", Schema.Ref("One player colonist"))
                    .Prop("target", Schema.Ref("Existing visible item or patient id"))
                    .Prop("work_type", Schema.String("Exact work type defName, e.g. Construction or Hauling."))
                    .Prop("count", Schema.Integer("Items to take, default 1.", 1, 200))
                    .Prop("with_ammo", Schema.Boolean("equip: after successful equip, queue pickup of compatible existing CE ammo."))
                    .Prop("ammo_count", Schema.Integer("with_ammo: desired pickup count (default 30, bounded by stack/carry capacity).", 1, 200))
                    .Prop("order_id", Schema.Integer("Id returned by this tool."))
                    .Prop("allow_exposed", Schema.Boolean("Allow an exposed rescue/medical route; default false."))
                    .ToJson(),
                Preview = (ctx, a) => "Rimling.Auto3.OrderPreview".Translate(ActionLabel(a.GetString("action", "")), a["pawn"]?.ToJson() ?? "", a["target"]?.ToJson() ?? "").Resolve(),
                Execute = Execute
            });
        }

        static string ActionLabel(string action) => ("Rimling.Auto3.Action." + action.ToLowerInvariant()).Translate().Resolve();

        static ToolResult Block(string reason) => ToolResult.Fail("blocked", reason);

        static ToolResult Execute(ToolContext ctx, JsonValue a)
        {
            string action = a.GetString("action", "").ToLowerInvariant();
            if (action == "status" || action == "cancel") return PawnOrderTracker.Query(a.GetInt("order_id"), action == "cancel");
            if (!RequireMap(out var map, out var fail)) return fail;
            if (ToolRegistry.IsFairAutopilot(ctx) && (action == "equip" || action == "wear") && CriticalCareInProgress(map))
                return Block("A rescue or urgent tend job is already in progress. Do not interrupt the emergency with routine equipment changes; finish or secure critical care first.");
            var refs = new Refs(map);
            if (!refs.TryPawn(a["pawn"], out var p, out var why)) return NotFound(why);
            if (p.Faction != Faction.OfPlayer || !p.IsColonistPlayerControlled || p.Dead || p.Downed || p.InMentalState || !p.Spawned)
                return Block("Pawn is not a controllable, standing player colonist on this map.");
            if (!p.health.capacities.CapableOf(PawnCapacityDefOf.Manipulation)) return Block("Pawn cannot manipulate objects.");
            Thing target = null;
            if (action != "reload")
            {
                // Held gear is absent from the map thing index. Repeated ID-based equip/wear is a true no-op.
                if (Refs.TryParseId(a["target"], out int gearId, out string loadId))
                {
                    bool Matches(Thing gear) => gear != null && (loadId != null ? gear.GetUniqueLoadID() == loadId : gear.thingIDNumber == gearId);
                    if (action == "equip" && Matches(p.equipment?.Primary)) return ToolResult.NoChange("Already equipped.");
                    if (action == "wear" && p.apparel?.WornApparel.Any(Matches) == true) return ToolResult.NoChange("Already worn.");
                }
                if (!refs.TryThing(a["target"], out target, out why)) return NotFound(why);
                if (action == "equip" && p.equipment?.Primary == target) return ToolResult.NoChange("Already equipped.");
                if (action == "wear" && target is Apparel worn && p.apparel?.WornApparel.Contains(worn) == true) return ToolResult.NoChange("Already worn.");
                if (!target.Spawned || target.Map != map || target.Position.Fogged(map)) return Block("Target must be visible and spawned on this map.");
                if (target.IsBurning() || target.IsForbidden(p)) return Block("Target is burning, forbidden or outside the allowed area. Resolve that first.");
                if (target != p && !p.CanReserveAndReach(target, PathEndMode.ClosestTouch, Danger.Some)) return Block("Target is reserved, unreachable or the route is dangerous.");
            }
            var existing = PawnOrderTracker.Existing(p, action, target);
            if (existing != null) return existing;
            Job job = null;
            WorkGiver_Scanner scanner = null;
            bool draftForTend = false;
            switch (action)
            {
                case "equip":
                    if (p.equipment == null || !(target is ThingWithComps eq) || eq.TryGetComp<CompEquippable>() == null) return Block("Target is not equippable.");
                    if (target.def.IsWeapon && p.WorkTagIsDisabled(WorkTags.Violent)) return Block("Pawn is incapable of violence.");
                    if (target.def.IsRangedWeapon && p.WorkTagIsDisabled(WorkTags.Shooting)) return Block("Pawn is incapable of shooting.");
                    if (p.IsQuestLodger() && !EquipmentUtility.QuestLodgerCanEquip(target, p)) return Block("Quest lodger cannot equip this item.");
                    if (!EquipmentUtility.CanEquip(target, p, out why)) return Block(why);
                    if (!EquipmentUtility.GetPersonaWeaponConfirmationText(target, p).NullOrEmpty()) return Block("Persona bond needs the player's native confirmation.");
                    job = JobMaker.MakeJob(JobDefOf.Equip, target); break;
                case "wear":
                    if (!(target is Apparel app) || p.apparel == null || !ApparelUtility.HasPartsToWear(p, target.def) || p.apparel.WouldReplaceLockedApparel(app)) return Block("Apparel cannot be worn or would replace locked apparel.");
                    if (!EquipmentUtility.CanEquip(target, p, out why)) return Block(why);
                    // Bandwidth-loss confirmation must remain with the player; don't bypass it via a direct job.
                    if (p.apparel.WornApparel.Any(x => (x.def.comps?.Any(c => c.compClass?.Name.IndexOf("Band", StringComparison.OrdinalIgnoreCase) >= 0) ?? false))) return Block("Mechanitor apparel replacement requires the player's native menu.");
                    job = JobMaker.MakeJob(JobDefOf.Wear, target); break;
                case "rescue":
                case "tend":
                    if (!(target is Pawn patient) || patient.Dead || (patient.HostileTo(p) && !patient.Downed)) return Block("Invalid patient.");
                    if (!a.GetBool("allow_exposed") && (Exposed(p, patient) || !CombatOrderGuard.SafeRoute(p, p.Position, patient, PathEndMode.ClosestTouch, medical: true))) return Block("Medical route is blocked or exposed to a visible enemy. Secure it or explicitly allow_exposed.");
                    if (patient.playerSettings?.medCare == MedicalCareCategory.NoCare) return Block("Patient medical care is disabled.");
                    if (action == "rescue")
                    {
                        if (!patient.Downed || patient.HostileTo(p) || patient.IsPrisonerOfColony || patient.IsColonyMech || patient == p) return Block("Rescue needs a downed, non-hostile patient; use prisoner/mech tools for those roles.");
                        var bed = RestUtility.FindBedFor(patient, p, checkSocialProperness: false);
                        if (bed == null || !p.CanReserveAndReach(bed, PathEndMode.Touch, Danger.Some)) return Block("No suitable reachable, reservable bed. Place a sleeping spot or medical bed first.");
                        if (!a.GetBool("allow_exposed") && !CombatOrderGuard.SafeRoute(p, patient.Position, bed, PathEndMode.Touch, medical: true)) return Block("Carry route from patient to bed is exposed or blocked.");
                        job = JobMaker.MakeJob(JobDefOf.Rescue, patient, bed); job.count = 1;
                    }
                    else
                    {
                        if (p.WorkTypeIsDisabled(WorkTypeDefOf.Doctor)) return Block("Pawn cannot doctor.");
                        if (!patient.health.HasHediffsNeedingTend()) return ToolResult.NoChange("Patient needs no tending.");
                        if (patient == p && !(p.playerSettings?.selfTend ?? false)) return Block("Self-tend is disabled.");
                        if (patient.InAggroMentalState) return Block("Patient is aggressive.");
                        draftForTend = !patient.InBed() && !p.Drafted;
                        Thing med = HealthAIUtility.FindBestMedicine(p, patient, onlyUseInventory: !patient.InBed() || p.Drafted);
                        job = JobMaker.MakeJob(JobDefOf.TendPatient, patient, med);
                        job.count = 1; job.draftedTend = p.Drafted || draftForTend;
                    }
                    break;
                case "prioritize_work":
                    string wtName = (a.GetString("work_type", "") ?? "").Trim();
                    var wt = DefDatabase<WorkTypeDef>.GetNamedSilentFail(wtName)
                        ?? DefDatabase<WorkTypeDef>.AllDefsListForReading.FirstOrDefault(d => string.Equals(d.defName, wtName, System.StringComparison.OrdinalIgnoreCase)
                            || string.Equals(d.labelShort, wtName, System.StringComparison.OrdinalIgnoreCase) || string.Equals(d.gerundLabel, wtName, System.StringComparison.OrdinalIgnoreCase)
                            || string.Equals(d.pawnLabel, wtName, System.StringComparison.OrdinalIgnoreCase));
                    if (wt == null) return Invalid("Give a work_type (defName or name), e.g. Construction, Growing, Hauling, Cooking.");
                    if (p.WorkTypeIsDisabled(wt) || p.workSettings == null || p.workSettings.GetPriority(wt) == 0) return Block("Work type is disabled or unassigned.");
                    foreach (var def in wt.workGiversByPriority)
                    {
                        if (!def.directOrderable || (p.Drafted && !def.canBeDoneWhileDrafted) || p.WorkTagIsDisabled(def.workTags)) continue;
                        if (!(def.Worker is WorkGiver_Scanner sc) || sc.MissingRequiredCapacity(p) != null || sc.ShouldSkip(p, true)) continue;
                        if (!sc.PotentialWorkThingRequest.Accepts(target) && !(sc.PotentialWorkThingsGlobal(p)?.Contains(target) ?? false)) continue;
                        if (!sc.HasJobOnThing(p, target, true)) continue;
                        job = sc.JobOnThing(p, target, true);
                        if (job == null || job.def == JobDefOf.Research) { job = null; continue; }
                        scanner = sc; job.workGiverDef = def; break;
                    }
                    if (job == null) return Block("No native prioritized job is currently available. Check materials, skill, reservations, bills and access.");
                    break;
                case "take":
                    if (!CombatExtendedAdapter.IsCompatibleAmmo(p, target.def)) return Block("take currently accepts only ammunition compatible with the equipped CE weapon.");
                    int count = Math.Min(a.GetInt("count", 1), target.stackCount);
                    if (count < 1 || count > 200) return Invalid("count must be 1..200.");
                    if (!CombatExtendedAdapter.CanCarry(p, target, count)) return Block("Ammunition exceeds CE mass/bulk capacity or CE capability is unavailable.");
                    job = JobMaker.MakeJob(JobDefOf.TakeInventory, target); job.count = count; break;
                case "reload":
                    var ce = CombatExtendedAdapter.State(p);
                    if (ce != null && ce.GetInt("magazine_size") > 0 && ce.GetInt("magazine") >= ce.GetInt("magazine_size")) return ToolResult.NoChange("Magazine already full.");
                    job = CombatExtendedAdapter.ReloadJob(p, out why);
                    if (job == null) return Block(why); break;
                default: return Invalid("Unknown action. Use equip, wear, rescue, tend, prioritize_work, take, reload, status or cancel.");
            }
            if (draftForTend)
            {
                if (p.drafter == null || !p.drafter.ShowDraftGizmo) return Block("Field tending requires a draftable doctor.");
                p.drafter.Drafted = true;
            }
            job.playerForced = true;
            bool accepted;
            try { accepted = scanner == null ? p.jobs.TryTakeOrderedJob(job, JobTag.Misc) : p.jobs.TryTakeOrderedJobPrioritizedWork(job, scanner, target.Position); }
            catch { if (draftForTend && p.CurJob != job) p.drafter.Drafted = false; throw; }
            if (!accepted) { if (draftForTend) p.drafter.Drafted = false; return Block("Native job system refused the order; nothing completed."); }
            if (draftForTend && ToolRegistry.IsFairAutopilot(ctx) && Rimling.Brain.CombatWatcher.AnyFight)
                CombatRecoveryState.Note("draft:" + p.thingIDNumber, "undrafted", "drafted",
                    "undraft " + Label(p) + " (id " + p.thingIDNumber + ") after field tending is secure");
            return PawnOrderTracker.Accept(p, job, action, target, draftForTend, action == "equip" && a.GetBool("with_ammo"), a.GetInt("ammo_count", 30))
                .WithChange("Rimling.Auto3.OrderChanged".Translate(p.LabelShort, ActionLabel(action)).Resolve());
        }

        static bool CriticalCareInProgress(Map map)
        {
            foreach (var p in map.mapPawns.FreeColonistsSpawned)
            {
                var job = p.CurJob;
                if (job == null || (job.def != JobDefOf.Rescue && job.def != JobDefOf.TendPatient)) continue;
                var patient = job.targetA.Thing as Pawn;
                if (patient != null && !patient.Dead && (patient.Downed || patient.health.hediffSet.BleedRateTotal > 0.01f)) return true;
            }
            return false;
        }

        static bool Exposed(Pawn p, Pawn patient) => p.Map.mapPawns.AllPawnsSpawned.Any(e =>
            !e.Dead && !e.Downed && !e.Position.Fogged(p.Map) && e.HostileTo(p) &&
            ((e.Position.DistanceTo(p.Position) < 30 && GenSight.LineOfSight(e.Position, p.Position, p.Map)) ||
             (e.Position.DistanceTo(patient.Position) < 30 && GenSight.LineOfSight(e.Position, patient.Position, p.Map))));
    }
}
