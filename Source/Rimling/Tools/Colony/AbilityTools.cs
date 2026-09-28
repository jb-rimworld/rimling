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
    // Abilities use their native validation and job driver. Never call Activate directly: that would
    // bypass warmup, resources and ordinary gameplay. Mods inheriting Ability participate naturally.
    [RimlingToolProvider]
    public static class AbilityTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef {
                Name = "pawn_abilities", Category = "abilities", Tier = ToolTier.Help, Scope = ToolScope.InGame, Mutates = true,
                ReadActions = new HashSet<string> { "list" },
                Description = "List or cast one pawn's real learned abilities (psycasts, gene/ideology/mod abilities using RimWorld Ability). list reports cooldowns, charges, native disabled reasons and target requirements. cast validates native targeting and queues a normal casting job; no instant effects, free resources or cooldown resets. World targets and two-stage/custom targeting need dedicated adapters and are reported unsupported.",
                ParametersSchema = Schema.Object().Prop("action",Schema.Enum("Operation","list","cast"),true)
                    .Prop("pawn",Schema.Ref("Controllable pawn"),true).Prop("ability",Schema.String("Ability id or exact defName from list; required for cast."))
                    .Prop("target",Schema.Ref("Visible thing/pawn target id; omit for a self ability."))
                    .Prop("x",Schema.Integer("Target cell x")).Prop("z",Schema.Integer("Target cell z"))
                    .Prop("warning_token",Schema.String("Exact warning token returned for this pawn/ability/target and native consequence text."))
                    .Prop("accept_warning",Schema.Boolean("Only after reading a native consequence warning: accept the stated consequences for this specific cast."))
                    .ToJson(), Preview = (ctx,a) => "Cast " + a.GetString("ability") + " by pawn " + a.GetString("pawn"), Execute = Execute
            });
        }
        public static bool IsDeveloperGizmo(Command_Ability command)
        {
#if RW15_OR_NEWER
            if (command.devGizmo) return true;
#endif
            string label=command.defaultLabel ?? "";
            return label.TrimStart().StartsWith("DEV",StringComparison.OrdinalIgnoreCase) || label.TrimStart().StartsWith("Debug",StringComparison.OrdinalIgnoreCase);
        }
        public static JsonValue Describe(Ability ability)
        {
            var row = JsonValue.NewObject().Set("id",ability.Id).Set("def",ability.def.defName).Set("label",ability.def.label)
                .Set("cooldown_ticks",ability.CooldownTicksRemaining)
                .Set("target_required",ability.def.targetRequired).Set("mod",ability.def.modContentPack?.PackageId ?? "");
            #if RW15_OR_NEWER
            row.Set("charges",ability.RemainingCharges);
#endif
            string reason = null;
            bool disabled = ability.GizmoDisabled(out reason);
            bool unsupported = ability.def.targetWorldCell || ability.verb.DestinationSelector != null;
            row.Set("status",unsupported ? "unsupported" : disabled ? "blocked" : "available");
            if (unsupported) row.Set("reason","World or multi-stage targeting requires a dedicated adapter.");
            else if (disabled) row.Set("reason",reason ?? "Native ability unavailable.");
            if (ability.def.description != null) row.Set("description",ability.def.description);
            return row;
        }
        static ToolResult Execute(ToolContext ctx, JsonValue args)
        {
            if (!RequireMap(out var map,out var fail)) return fail;
            if (!new Refs(map).TryPawn(args["pawn"],out var pawn,out var error)) return NotFound(error);
            if (pawn.Faction != Faction.OfPlayer || !pawn.Spawned || pawn.Map != map) return ToolResult.Fail("forbidden","Only spawned colony pawns on the addressed map.");
            var abilities = pawn.abilities?.AllAbilitiesForReading?.ToList() ?? new List<Ability>();
            // Some ideology role abilities are supplied as gizmos rather than in the pawn tracker.
            foreach (var gizmo in pawn.GetGizmos().OfType<Command_Ability>()) if (!IsDeveloperGizmo(gizmo) && gizmo.Ability != null && !abilities.Contains(gizmo.Ability)) abilities.Add(gizmo.Ability);
            if (args.GetString("action") == "list") { var rows = JsonValue.NewArray(); foreach (var ability in abilities) rows.Add(Describe(ability)); return ToolResult.NoChange("Native learned abilities; cast availability is rechecked when ordered.",rows); }
            if ((!pawn.IsColonistPlayerControlled && !pawn.IsColonyMechPlayerControlled) || pawn.Downed || pawn.Dead || pawn.InMentalState || pawn.jobs == null) return ToolResult.Fail("blocked","Pawn cannot take a casting order.");
            var query = args.GetString("ability");
            var chosen = abilities.FirstOrDefault(x => x.Id.ToString() == query || x.def.defName == query);
            if (chosen == null) return NotFound("Unknown learned ability; list abilities first.");
            if (chosen.def.targetWorldCell || chosen.verb.DestinationSelector != null) return ToolResult.Fail("unavailable","World or two-stage targeting requires a dedicated adapter; no cast was issued.");
            if (chosen.GizmoDisabled(out var reason) || !chosen.CanQueueCast) return ToolResult.Fail("blocked",reason ?? "Native ability cannot be queued.");
            LocalTargetInfo target = pawn;
            if (args.Has("target"))
            {
                if (!new Refs(map).TryThing(args["target"],out var thing,out error)) return NotFound(error);
                if (!thing.Spawned || thing.Map != map || thing.Position.Fogged(map)) return ToolResult.Fail("blocked","Target must be visible on this map.");
                target = thing;
            }
            else if (args.Has("x") && args.Has("z"))
            {
                var cell = new IntVec3(args.GetInt("x"),0,args.GetInt("z"));
                if (!cell.InBounds(map) || cell.Fogged(map)) return ToolResult.Fail("blocked","Target cell must be visible on this map.");
                target = cell;
            }
            else if (chosen.def.targetRequired) return Invalid("This ability requires target or x/z.");
            if (chosen.verb.targetParams == null || !chosen.verb.targetParams.CanTarget(target.ToTargetInfo(map)) || !chosen.CanApplyOn(target) || !chosen.verb.ValidateTarget(target,false)) return ToolResult.Fail("blocked","Native ability targeting rejected this target.");
            // An effect component may require extra choices or wrap the cast callback. Such custom
            // confirmation flows must be adapted explicitly, not replaced by a boolean bypass.
            foreach (var effect in chosen.EffectComps)
                if (effect.ConfirmationDialog(target, () => { }) != null)
                    return ToolResult.Fail("unavailable","This ability's effect component has a custom confirmation workflow; a typed adapter is required before casting.");
            var warning = chosen.ConfirmationDialog(target, () => { });
            if (warning != null)
            {
                if (warning.GetType() != typeof(Dialog_MessageBox)) return ToolResult.Fail("unavailable","Custom ability confirmation window requires a typed adapter.");
                string text = chosen.def.confirmationDialogText?.Formatted(pawn.Named("PAWN")).ToString() ?? warning.GetType().Name;
                string token = ObservationFingerprint.Hash(AgentTurnContext.GameGeneration + "|" + map.uniqueID + "|" + pawn.thingIDNumber + "|" + chosen.Id + "|" + target.ToString() + "|" + text);
                if (!args.GetBool("accept_warning") || args.GetString("warning_token") != token)
                    return ToolResult.Fail("blocked","Native consequence warning: " + text + ". Inspect the consequences, then repeat this exact cast with accept_warning=true and warning_token.")
                        .WithData(JsonValue.NewObject().Set("warning",text).Set("warning_token",token));
            }
            if (chosen.verb.verbProps.nonInterruptingSelfCast)
            {
                if (!chosen.verb.TryStartCastOn(pawn)) return ToolResult.Fail("blocked","Native self-cast was refused.");
                var immediate = ToolResult.Success("Self-cast started; verify ability state before claiming its effect.",Describe(chosen)).WithChange("Started " + chosen.def.label);
                immediate.Status = "in_progress"; return immediate;
            }
            var job = chosen.GetJob(target,LocalTargetInfo.Invalid);
            job.playerForced = true;
            if (!pawn.jobs.TryTakeOrderedJob(job,JobTag.Misc)) return ToolResult.Fail("blocked","Native job system refused the cast.");
            return PawnOrderTracker.Accept(pawn,job,"cast_ability:" + chosen.def.defName,target.HasThing ? target.Thing : null)
                .WithChange("Ordered " + chosen.def.label + " for " + pawn.LabelShort);
        }
    }
}
