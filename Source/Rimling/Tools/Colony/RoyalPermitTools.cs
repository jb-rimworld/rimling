using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // Native royal-aid menu -> native targeting -> normal costs/cooldown. No direct incident,
    // resource spawning or private CallAid reflection. Only known vanilla workers use this adapter.
    [RimlingToolProvider]
    public static class RoyalPermitTools
    {
        static readonly HashSet<string> Workers = new HashSet<string> { "RoyalTitlePermitWorker_CallAid", "RoyalTitlePermitWorker_CallShuttle",
            "RoyalTitlePermitWorker_DropResources", "RoyalTitlePermitWorker_OrbitalStrike", "RoyalTitlePermitWorker_CallLaborers" };
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "royal_permits", Category = "royalty", Tier = ToolTier.Help, Scope = ToolScope.InGame, Mutates = true,
                ReadActions = new HashSet<string> { "list" },
                Description = "List or use an owned Royalty permit through normal native aid options, targeting, favor costs and cooldowns. " +
                    "list returns exact permit/faction/option, favor_cost and last_used_tick. use requires those observed values plus visible x/z. " +
                    "Supports vanilla map-targeted military aid, resources, laborers, orbital strike and shuttle. Custom workers/world travel need adapters. " +
                    "A native consequence warning returns a warning_token; inspect it before retrying that exact request with the token. A used permit is accepted; verify delivery/effect separately.",
                ParametersSchema = Schema.Object().Prop("action", Schema.Enum("Operation", "list", "use"), true)
                    .Prop("pawn", Schema.Ref("Royal permit holder"), true).Prop("permit", Schema.String("Exact owned permit defName"))
                    .Prop("faction", Schema.Integer("Faction id from list")).Prop("option", Schema.Integer("Native option index", 0))
                    .Prop("expected_favor_cost", Schema.Integer("Quoted favor_cost from list", 0))
                    .Prop("expected_last_used_tick", Schema.Integer("Observed last_used_tick from list"))
                    .Prop("x", Schema.Integer("Target cell x")).Prop("z", Schema.Integer("Target cell z"))
                    .Prop("warning_token", Schema.String("Token returned by a previous native consequence warning for this exact cast"))
                    .ToJson(), Preview = (ctx, a) => "Use royal permit " + a.GetString("permit") + " (favor cost " + a.GetInt("expected_favor_cost") + ")", Execute = Execute
            });
        }
        static bool Supported(RoyalTitlePermitWorker worker) => worker != null && worker.GetType().Assembly == typeof(RoyalTitlePermitWorker).Assembly
            && Workers.Contains(worker.GetType().Name) && worker is RoyalTitlePermitWorker_Targeted;
        static int Cost(Pawn pawn, FactionPermit permit)
        {
            int elapsed = Math.Max(0, (Find.TickManager?.TicksGame ?? 0) - permit.LastUsedTick);
            return permit.LastUsedTick < 0 || elapsed >= permit.Permit.CooldownTicks ? 0 : permit.Permit.royalAid.favorCost;
        }
        static ToolResult Execute(ToolContext ctx, JsonValue a)
        {
            if (!ModsConfig.RoyaltyActive) return ToolResult.Fail("unavailable", "Royalty is not active.");
            if (!RequireMap(out var map, out var fail)) return fail;
            if (!new Refs(map).TryPawn(a["pawn"], out var pawn, out var error)) return NotFound(error);
            if (pawn.Faction != Faction.OfPlayer || !pawn.Spawned || pawn.Map != map || pawn.royalty == null)
                return ToolResult.Fail("forbidden", "Needs a spawned colony permit holder on this map.");
            var permits = pawn.royalty.AllFactionPermits.ToList();
            if (a.GetString("action") == "list")
            {
                var rows = JsonValue.NewArray();
                foreach (var p in permits)
                {
                    var worker = p.Permit.Worker;
                    var row = JsonValue.NewObject().Set("permit", p.Permit.defName).Set("label", p.Permit.label)
                        .Set("faction", p.Faction.loadID).Set("faction_name", p.Faction.Name).Set("favor", pawn.royalty.GetFavor(p.Faction))
                        .Set("favor_cost", Cost(pawn, p)).Set("last_used_tick", p.LastUsedTick).Set("cooldown_ticks", p.Permit.CooldownTicks)
                        .Set("worker", worker.GetType().Name).Set("adapter", Supported(worker) ? "native_map_targeting" : "unsupported");
                    var options = JsonValue.NewArray();
                    if (Supported(worker))
                    {
                        int i = 0;
                        foreach (var option in worker.GetRoyalAidOptions(map, pawn, p.Faction) ?? Enumerable.Empty<FloatMenuOption>())
                            options.Add(JsonValue.NewObject().Set("option", i++).Set("label", option.Label).Set("available", !option.Disabled && option.action != null));
                    }
                    row["options"] = options; rows.Add(row);
                }
                return ToolResult.NoChange("Owned permits and current native availability. Using a permit may consume favor or start a cooldown.", rows);
            }
            if (map != Find.CurrentMap) return ToolResult.Fail("wrong_scope", "Native permit targeting requires the visible map; camera was not changed.");
            if (pawn.Dead || pawn.Downed || pawn.InMentalState) return ToolResult.Fail("blocked", "Permit holder cannot give this order.");
            if (Find.Targeter.IsTargeting) return ToolResult.Fail("blocked", "Another targeting interaction is active; it was left untouched.");
            foreach (string field in new[] { "permit", "faction", "expected_favor_cost", "expected_last_used_tick", "x", "z" })
                if (!a.Has(field)) return Invalid("use requires " + field + "; list first.");
            var selected = permits.FirstOrDefault(p => p.Permit.defName == a.GetString("permit") && p.Faction.loadID == a.GetInt("faction"));
            if (selected == null) return NotFound("This pawn does not own the named permit from that faction.");
            if (!Supported(selected.Permit.Worker)) return ToolResult.Fail("unavailable", "This custom/world permit needs its own validated adapter.");
            int before = selected.LastUsedTick, favor = pawn.royalty.GetFavor(selected.Faction), cost = Cost(pawn, selected);
            if (before != a.GetInt("expected_last_used_tick") || cost != a.GetInt("expected_favor_cost"))
                return ToolResult.Fail("stale_state", "Permit cooldown or favor quote changed. List again; no permit was used.");
            var cell = new IntVec3(a.GetInt("x"), 0, a.GetInt("z"));
            if (!cell.InBounds(map) || cell.Fogged(map)) return ToolResult.Fail("blocked", "Target must be visible and in bounds.");
            var native = (RoyalTitlePermitWorker_Targeted)selected.Permit.Worker;
            var choices = (native.GetRoyalAidOptions(map, pawn, selected.Faction) ?? Enumerable.Empty<FloatMenuOption>()).ToList();
            int choice = a.GetInt("option", 0);
            if (choice < 0 || choice >= choices.Count) return Invalid("Unknown native option index; list again.");
            var chosen = choices[choice];
            if (chosen.Disabled || chosen.action == null) return ToolResult.Fail("blocked", chosen.Label);
            var windows = Find.WindowStack.Windows.ToList();
            var confirmations = new List<Dialog_MessageBox>();
            try
            {
                chosen.action(); // normal menu handler sets the targeting parameters and checks consequences
                var added = Find.WindowStack.Windows.Except(windows).ToList();
                foreach (var window in added)
                {
                    if (!(window is Dialog_MessageBox dialog) || dialog.buttonAAction == null)
                        return ToolResult.Fail("unavailable", "The native permit opened an unsupported custom dialog; no completion is claimed.");
                    confirmations.Add(dialog);
                    string warning = dialog.text.Resolve();
                    string token;
                    using (var sha = SHA256.Create()) token = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(
                        pawn.ThingID + "|" + selected.Permit.defName + "|" + selected.Faction.loadID + "|" + choice + "|" + before + "|" + cost + "|" + cell + "|" + warning)));
                    if (a.GetString("warning_token") != token)
                        return ToolResult.Fail("blocked", "Native consequence warning: " + warning).WithData(JsonValue.NewObject().Set("warning_token", token).Set("favor_cost", cost));
                    dialog.buttonAAction();
                }
                if (!ReferenceEquals(Find.Targeter.targetingSource, native))
                    return ToolResult.Fail("unavailable", "The native permit did not enter the expected target stage. Inspect its current state.");
                LocalTargetInfo target = cell;
                if (native.targetParams == null || !native.targetParams.CanTarget(new TargetInfo(cell, map)) || !native.ValidateTarget(target, false))
                    return ToolResult.Fail("blocked", "Native permit targeting rejected this cell. No target order was issued.");
                native.OrderForceTarget(target);
                if (selected.LastUsedTick == before && pawn.royalty.GetFavor(selected.Faction) == favor)
                    return ToolResult.Fail("blocked", "The native permit did not record use. Inspect the map/alerts before retrying.");
                var result = ToolResult.Success("Native permit used; delivery/effect must still be verified in the game.", JsonValue.NewObject()
                    .Set("permit", selected.Permit.defName).Set("last_used_tick", selected.LastUsedTick).Set("favor_before", favor)
                    .Set("favor_after", pawn.royalty.GetFavor(selected.Faction)).Set("map_id", map.uniqueID)).WithChange("Used " + selected.Permit.label);
                result.Status = "accepted"; return result;
            }
            finally
            {
                if (ReferenceEquals(Find.Targeter.targetingSource, native)) Find.Targeter.StopTargeting();
                // Only our own transient confirmation windows are closed; no preexisting user interaction changes.
                foreach (var dialog in confirmations)
                    if (Find.WindowStack.Windows.Contains(dialog)) dialog.Close(doCloseSound: false);
            }
        }
    }
}
