using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    [RimlingToolProvider]
    public static class MechTools
    {
        static readonly HashSet<string> NativeModes = new HashSet<string> { "Work", "Recharge", "SelfShutdown", "Escort" };
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef { Name = "manage_mechs", Category = "biotech", Tier = ToolTier.Help, Scope = ToolScope.InGame, Mutates = true,
                ReadActions = new HashSet<string> { "list" },
                Description = "Inspect a mechanitor's real control groups, bandwidth, mechs, work modes and recharge thresholds; change an existing group's normal mode, assign an already-controlled mech, or configure recharge thresholds. Uses native control-group methods, never recruits mechs, grants bandwidth or creates groups. Custom modes requiring targets are explicitly unsupported.",
                ParametersSchema = Schema.Object().Prop("action",Schema.Enum("Operation","list","mode","assign","recharge"),true)
                    .Prop("mechanitor",Schema.Ref("Spawned colony mechanitor"),true).Prop("group",Schema.Integer("Existing 1-based control group index from list.",1))
                    .Prop("mode",Schema.String("Exact available work-mode def from list."))
                    .Prop("mech",Schema.Ref("Already-controlled mech to assign to this group."))
                    .Prop("charge_min",JsonValue.NewObject().Set("type","number").Set("description","Start recharging below this fraction.").Set("minimum",0).Set("maximum",1)).Prop("charge_max",JsonValue.NewObject().Set("type","number").Set("description","Recharge until this fraction.").Set("minimum",0).Set("maximum",1)).ToJson(),
                Preview = (ctx,a) => "Manage existing mech control group " + a.GetString("group") + " for " + a.GetString("mechanitor"), Execute = Execute });
        }
        static JsonValue Snapshot(Pawn controller)
        {
            var tracker = controller.mechanitor;
            var data = JsonValue.NewObject().Set("mechanitor",controller.thingIDNumber).Set("bandwidth_used",tracker.UsedBandwidth).Set("bandwidth_total",tracker.TotalBandwidth);
            var report = tracker.CanControlMechs; data.Set("can_control",report.Accepted); if (!report.Accepted) data.Set("blocked_reason",report.Reason ?? "Native mech control blocked.");
            var groups = JsonValue.NewArray();
            foreach (var group in tracker.controlGroups)
            {
                var row = JsonValue.NewObject().Set("group",group.Index).Set("mode",group.WorkMode.defName)
                    .Set("charge_min",group.mechRechargeThresholds.min).Set("charge_max",group.mechRechargeThresholds.max);
                var mechs = JsonValue.NewArray();
                foreach (var mech in group.MechsForReading)
                    mechs.Add(JsonValue.NewObject().Set("id",mech.thingIDNumber).Set("name",mech.LabelShort).Set("def",mech.def.defName)
                        .Set("map_id",mech.MapHeld?.uniqueID ?? -1).Set("drafted",mech.Drafted).Set("energy",mech.needs?.energy?.CurLevelPercentage ?? -1));
                row["mechs"] = mechs; groups.Add(row);
            }
            data["groups"] = groups;
            var modes = JsonValue.NewArray(); foreach (var mode in DefDatabase<MechWorkModeDef>.AllDefsListForReading)
                modes.Add(JsonValue.NewObject().Set("def",mode.defName).Set("label",mode.label).Set("description",mode.description)
                    .Set("status",NativeModes.Contains(mode.defName) && mode.modContentPack?.IsOfficialMod == true ? "available" : "unsupported")
                    .Set("reason",NativeModes.Contains(mode.defName) && mode.modContentPack?.IsOfficialMod == true ? "Uses native group work-mode command." : "Custom targeting/workflow requires a typed adapter."));
            data["work_modes"] = modes;
            return data;
        }
        static ToolResult Execute(ToolContext ctx, JsonValue args)
        {
            if (!ModsConfig.BiotechActive) return ToolResult.Fail("unavailable","Biotech is not active.");
            if (!RequireMap(out var map,out var failure)) return failure;
            if (!new Refs(map).TryPawn(args["mechanitor"],out var controller,out var error)) return NotFound(error);
            if (!controller.IsColonistPlayerControlled || !controller.Spawned || controller.Map != map || controller.mechanitor == null) return ToolResult.Fail("blocked","Requires a spawned player-controlled mechanitor on this map.");
            var tracker = controller.mechanitor;
            string action = args.GetString("action");
            if (action == "list") return ToolResult.NoChange("Native mech control state.",Snapshot(controller));
            var control = tracker.CanControlMechs; if (!control.Accepted) return ToolResult.Fail("blocked",control.Reason ?? "Native mech control unavailable.");
            int index = args.GetInt("group") - 1;
            if (index < 0 || index >= tracker.controlGroups.Count) return Invalid("Choose an existing group index from list.");
            var group = tracker.controlGroups[index];
            if (action == "mode")
            {
                var mode = DefDatabase<MechWorkModeDef>.GetNamedSilentFail(args.GetString("mode",""));
                if (mode == null) return Invalid("Unknown mode; list native modes first.");
                if (!NativeModes.Contains(mode.defName) || mode.modContentPack?.IsOfficialMod != true) return ToolResult.Fail("unavailable","This custom mode needs a typed targeting adapter.");
                if (group.WorkMode == mode) return ToolResult.NoChange("Group already uses that mode.",Snapshot(controller));
                var old = group.WorkMode; var oldTarget = group.Target;
                group.SetWorkMode(mode);
                return ToolResult.Success("Native group work mode changed.",Snapshot(controller)).WithChange("Mech group " + group.Index + ": " + mode.label)
                    .WithUndo(() => group.SetWorkMode(old,oldTarget),"Restore prior mech group mode");
            }
            if (action == "assign")
            {
                if (!new Refs(map).TryPawn(args["mech"],out var mech,out error)) return NotFound(error);
                if (!mech.IsColonyMech || mech.GetOverseer() != controller || !mech.Spawned || mech.Map != map) return ToolResult.Fail("blocked","Mech must already be controlled by this mechanitor and spawned here.");
                var old = tracker.GetControlGroup(mech);
                if (old == group) return ToolResult.NoChange("Mech is already assigned to this group.");
                group.Assign(mech);
                return ToolResult.Success("Native group assignment changed.",Snapshot(controller)).WithChange("Assigned " + mech.LabelShort + " to group " + group.Index)
                    .WithUndo(() => { if (old != null) old.Assign(mech); },"Restore mech group assignment");
            }
            if (action == "recharge")
            {
                if (!args.Has("charge_min") || !args.Has("charge_max")) return Invalid("charge_min and charge_max are required.");
                float min = (float)args.GetDouble("charge_min"), max = (float)args.GetDouble("charge_max");
                if (min < 0 || max > 1 || min > max) return Invalid("Use 0 <= charge_min <= charge_max <= 1.");
                var old = group.mechRechargeThresholds;
                if (old.min == min && old.max == max) return ToolResult.NoChange("Recharge thresholds already match.");
                group.mechRechargeThresholds = new FloatRange(min,max);
                return ToolResult.Success("Native group recharge thresholds changed.",Snapshot(controller)).WithChange("Changed recharge thresholds for mech group " + group.Index)
                    .WithUndo(() => group.mechRechargeThresholds = old,"Restore recharge thresholds");
            }
            return Invalid("Unknown mech action.");
        }
    }
}
