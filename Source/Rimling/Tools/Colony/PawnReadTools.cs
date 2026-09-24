using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // get_colonists, get_pawn, get_work_table.
    [RimlingToolProvider]
    public static class PawnReadTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "get_colonists",
                Category = ReadCategory,
                Description = "List the free colonists (and slaves) on the current map. detail=brief: id, name, age, xenotype, mood %, health %, job, top 3 skills. " +
                              "detail=full adds traits, all skills with passions, enabled work types with priorities, the 3 strongest mood thoughts (negative first), " +
                              "injuries/illnesses, needs below 30 %, mental break risk and gear. Use the returned id numbers in other tools.",
                ParametersSchema = Schema.Object()
                    .Prop("detail", Schema.Enum("brief (default) or full.", "brief", "full"))
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => Colonists(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "get_pawn",
                Category = ReadCategory,
                Description = "Everything about one pawn (colonist, prisoner, animal, visitor or enemy): full detail as in get_colonists plus schedule " +
                              "(24 letters for hours 0-23: A=anything, W=work, J=recreation, S=sleep, M=meditate), apparel/food/drug policies, allowed area, " +
                              "backstory, ideoligion, inventory and work types the pawn is incapable of.",
                ParametersSchema = Schema.Object()
                    .Prop("pawn", Schema.Ref("The pawn"), true)
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => OnePawn(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "get_work_table",
                Category = ReadCategory,
                Description = "The Work tab as a compact matrix: work types in the game's priority order and, for every colonist, one number per work type " +
                              "(1 = highest, 4 = lowest, 0 = off, -1 = incapable). Also says whether manual priorities are on. Use before set_work_priorities.",
                ParametersSchema = Schema.Object().ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => WorkTable()
            });
        }

        static ToolResult Colonists(JsonValue a)
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            bool full = string.Equals(a.GetString("detail", "brief"), "full", System.StringComparison.OrdinalIgnoreCase);
            var cols = map.mapPawns.FreeColonists.ToList();
            var arr = JsonValue.NewArray();
            int used = 0;
            foreach (var p in cols)
                if (!AddWithBudget(arr, PawnInfo.Colonist(p, full, false), ref used)) break;
            var data = JsonValue.NewObject();
            data["colonists"] = arr;
            int listed = arr.Count;
            if (cols.Count > listed) data["notListed"] = StrArray(cols.Skip(listed).Select(p => p.thingIDNumber + " " + Label(p)));
            string text = cols.Count == 0 ? "No free colonists on this map." :
                cols.Count + " colonists" + (cols.Count > listed ? " (first " + listed + " in detail; use get_pawn for the others)" : "") + ".";
            return ToolResult.Success(text, data);
        }

        static ToolResult OnePawn(JsonValue a)
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            var refs = new Refs(map);
            if (!refs.TryPawn(a["pawn"], out var p, out var err, onMapOnly: false)) return NotFound(err);
            var o = PawnInfo.Colonist(p, true, true);
            if (p.MapHeld != map) o.Set("location", p.MapHeld != null ? "another map" : "away (caravan or travelling)");
            return ToolResult.Success(Label(p) + " (" + PawnInfo.Status(p) + ").", o);
        }

        static ToolResult WorkTable()
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            var works = PawnInfo.VisibleWorkTypes();
            var data = JsonValue.NewObject();
            bool manual = Find.PlaySettings.useWorkPriorities;
            data.Set("manualPriorities", manual);
            data["workTypes"] = StrArray(works.Select(PawnInfo.WorkLabel));
            var rows = JsonValue.NewArray();
            foreach (var p in map.mapPawns.FreeColonists.Take(30))
            {
                if (p.workSettings == null || !p.workSettings.EverWork) continue;
                var pr = JsonValue.NewArray();
                foreach (var w in works)
                    pr.Add(JsonValue.Of(p.WorkTypeIsDisabled(w) ? -1 : PawnInfo.RawPriority(p, w)));
                rows.Add(JsonValue.NewObject().Set("id", p.thingIDNumber).Set("name", Label(p)).Set("p", pr));
            }
            data["colonists"] = rows;
            string text = "Work matrix for " + rows.Count + " colonists. Column order = workTypes; 1 highest .. 4 lowest, 0 off, -1 incapable. " +
                          (manual ? "Manual priorities are ON." : "Manual priorities are OFF (every enabled job counts as 'on'; set_work_priorities turns them on when needed).");
            return ToolResult.Success(text, data);
        }
    }
}
