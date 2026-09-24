using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using UnityEngine;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // get_rooms: indoor rooms with role, impressiveness, cleanliness, temperature and owners.
    [RimlingToolProvider]
    public static class RoomTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "get_rooms",
                Category = ReadCategory,
                Description = "Indoor rooms on the current map: role (bedroom, dining room, hospital...), owners, size, bounds [x1,z1,x2,z2], impressiveness, beauty, " +
                              "cleanliness (value + in-game label) and temperature. Use it to find ugly/dirty/cold rooms or to explain mood thoughts about rooms.",
                ParametersSchema = Schema.Object()
                    .Prop("sort", Schema.Enum("best (default, most impressive first), worst (least impressive first) or largest.", "best", "worst", "largest"))
                    .Prop("role", Schema.String("Optional: only rooms whose role contains this text, e.g. 'bedroom'."))
                    .Prop("limit", Schema.Integer("Max rooms (default 12).", 1, 40))
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => Rooms(a)
            });
        }

        static string Stage(RoomStatDef def, float v)
        {
            try { return Strip(def.GetScoreStage(v)?.label); } catch { return null; }
        }

        static ToolResult Rooms(JsonValue a)
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            int limit = Mathf.Clamp(a.GetInt("limit", 12), 1, 40);
            string sort = (a.GetString("sort", "best") ?? "best").ToLowerInvariant();
            string role = a.GetString("role");

            var rooms = new List<(Room room, float imp, string role)>();
#if RW16
            foreach (var r in map.regionGrid.AllRooms)
#else
            foreach (var r in map.regionGrid.allRooms)
#endif
            {
                try
                {
                    if (r == null || !r.ProperRoom || r.PsychologicallyOutdoors || r.IsHuge) continue;
                    if (r.CellCount < 2) continue;
                    var first = r.Cells.FirstOrDefault();
                    if (first.IsValid && first.Fogged(map)) continue;
                    string rl = Strip(r.GetRoomRoleLabel());
                    if (!string.IsNullOrEmpty(role) && (rl == null || rl.IndexOf(role, StringComparison.OrdinalIgnoreCase) < 0) &&
                        (r.Role == null || r.Role.defName.IndexOf(role, StringComparison.OrdinalIgnoreCase) < 0)) continue;
                    rooms.Add((r, r.GetStat(RoomStatDefOf.Impressiveness), rl));
                }
                catch (Exception e) { LogOnce("room read", e); }
            }

            IEnumerable<(Room room, float imp, string role)> ordered;
            if (sort == "worst") ordered = rooms.OrderBy(x => x.imp);
            else if (sort == "largest") ordered = rooms.OrderByDescending(x => x.room.CellCount);
            else ordered = rooms.OrderByDescending(x => x.imp);

            var arr = JsonValue.NewArray();
            int used = 0;
            foreach (var x in ordered.Take(limit))
            {
                var r = x.room;
                var o = JsonValue.NewObject().Set("id", r.ID).Set("role", string.IsNullOrEmpty(x.role) ? "none" : x.role).Set("cells", r.CellCount);
                try { o["bounds"] = RectJson(r.ExtentsClose); } catch { }
                o.Set("impressiveness", (int)Math.Round(x.imp));
                var st = Stage(RoomStatDefOf.Impressiveness, x.imp);
                if (st != null) o.Set("impressivenessLabel", st);
                try { o.Set("beauty", Math.Round(r.GetStat(RoomStatDefOf.Beauty), 1)); } catch { }
                try
                {
                    float cl = r.GetStat(RoomStatDefOf.Cleanliness);
                    o.Set("cleanliness", Math.Round(cl, 2));
                    var cs = Stage(RoomStatDefOf.Cleanliness, cl);
                    if (cs != null) o.Set("cleanlinessLabel", cs);
                }
                catch { }
                try { o.Set("temperatureC", (int)Math.Round(r.Temperature)); } catch { }
                try
                {
                    var owners = r.Owners.Select(p => Label(p)).ToList();
                    if (owners.Count > 0) o["owners"] = StrArray(owners);
                }
                catch { }
                try { if (r.IsPrisonCell) o.Set("prison", true); } catch { }
                if (!AddWithBudget(arr, o, ref used)) break;
            }
            var data = JsonValue.NewObject();
            data["rooms"] = arr;
            if (rooms.Count > arr.Count) data.Set("notListed", rooms.Count - arr.Count);
            return ToolResult.Success(rooms.Count == 0 ? "No enclosed indoor rooms found." : rooms.Count + " rooms (" + sort + " first).", data);
        }
    }
}
