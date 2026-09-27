using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Rimling.Core;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // plan_rooms: several rooms as ONE compact block. Rooms share walls and sit in rows along a 1-cell corridor
    // (or back to back / in one row), every room has a door onto the corridor, a freezer sits next to the kitchen
    // with a door between them, and the block is placed where the ground is buildable and close to the colony
    // (reusing existing walls and rock where possible). Walls, doors and furniture are placed as blueprints.
    [RimlingToolProvider]
    public static class RoomBlockTool
    {
        const string ToolName = "plan_rooms";
        const int MaxRooms = 10;

        sealed class RoleInfo
        {
            public readonly string id;
            public readonly int a, b, group;
            public readonly string[] furniture;
            public RoleInfo(string id, int a, int b, int group, params string[] furniture) { this.id = id; this.a = a; this.b = b; this.group = group; this.furniture = furniture; }
        }

        // Standard inner sizes (floor cells, either orientation) and default furniture. group = order along a row
        // (food first so kitchen, freezer and dining room end up together; sleeping rooms together).
        static readonly RoleInfo[] Roles =
        {
            new RoleInfo("bedroom", 3, 4, 6, "bed", "end_table", "dresser", "light"),
            new RoleInfo("barracks", 5, 6, 7, "bed", "bed", "bed", "bed", "light"),
            new RoleInfo("kitchen", 4, 5, 0, "stove", "butcher_table", "light"),
            new RoleInfo("freezer", 5, 5, 0, "cooler"),
            new RoleInfo("dining", 6, 6, 1, "big_table", "chair", "chair", "chair", "chair", "light"),
            new RoleInfo("hospital", 5, 6, 5, "hospital_bed", "hospital_bed", "hospital_bed", "light"),
            new RoleInfo("storage", 6, 7, 2, "shelf", "shelf"),
            new RoleInfo("workshop", 5, 6, 3, "light"),
            new RoleInfo("lab", 4, 5, 4, "research_bench", "light"),
            new RoleInfo("prison", 4, 5, 8, "bed", "bed", "light"),
            new RoleInfo("other", 4, 4, 9),
        };

        static RoleInfo FindRole(string s)
        {
            var k = (s ?? "").Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
            switch (k)
            {
                case "bedrooms": case "bed_room": k = "bedroom"; break;
                case "barrack": case "dorm": case "dormitory": k = "barracks"; break;
                case "cooking": k = "kitchen"; break;
                case "fridge": case "cold_storage": case "cold_room": case "walk_in_freezer": k = "freezer"; break;
                case "dining_room": case "dining_hall": case "mess": case "mess_hall": k = "dining"; break;
                case "infirmary": case "medbay": case "medical": case "clinic": k = "hospital"; break;
                case "storeroom": case "warehouse": case "stockpile": k = "storage"; break;
                case "workroom": case "production": case "crafting": k = "workshop"; break;
                case "laboratory": case "research": case "research_lab": k = "lab"; break;
                case "jail": case "cell": case "prison_cell": k = "prison"; break;
                case "room": case "generic": case "rec": case "rec_room": case "recreation": k = "other"; break;
            }
            return Roles.FirstOrDefault(r => r.id == k);
        }

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = ToolName,
                Category = Category,
                Description =
                    "Plan several rooms as ONE compact building (walls, doors and furniture as blueprints) - use this instead of calling build_room " +
                    "several times. The planner does the layout itself: rooms share walls, sit in two rows along a 1-cell corridor (3+ rooms) or " +
                    "side by side (1-2 rooms), every room gets a door onto the corridor, the corridor gets a door at its end(s) facing the colony, " +
                    "a freezer is put next to the kitchen with a door between them and gets a cooler in its outer wall, and the dining room goes " +
                    "next to (or across the corridor from) the kitchen. You don't need to work out coordinates: it then searches a spot itself: flat buildable ground (no water, marsh, mud or soft sand), no zones, buildings " +
                    "or plans in the way, inside/near the home area, as close to the colony as possible, reusing existing walls and rock where " +
                    "they line up. Efficiency rules: plan ALL rooms of a building in one call; keep the standard sizes unless the player asks " +
                    "(inner floor sizes: bedroom 3x4, barracks 5x6, kitchen 4x5, freezer 5x5, dining 6x6, hospital 5x6, storage 6x7, workshop 5x6, " +
                    "lab 4x5, prison 4x5; bigger rooms only cost more walls and work); one bedroom per colonist is best for mood, barracks are cheap; " +
                    "leave furniture out to get sensible defaults for the role (furniture: [] = empty). Furniture keywords: " + RoomFurnisher.KeywordList +
                    ", or any buildable defName. The result contains an ASCII map (data.ascii, north up) and each room's inner rectangle " +
                    "(use it for create_zone: stockpile zones for storage/freezer). Things still to do afterwards are listed in the result.",
                ParametersSchema = Schema.Object()
                    .Prop("rooms", Schema.Array(Schema.Object()
                        .Prop("role", Schema.Enum("What the room is for.", Roles.Select(r => r.id).ToArray()), true)
                        .Prop("width", Schema.Integer("Inner width in floor cells (walls not counted). Default: standard size for the role.", 2, 15))
                        .Prop("height", Schema.Integer("Inner depth in floor cells (walls not counted). Default: standard size for the role.", 2, 15))
                        .Prop("furniture", Schema.Array(Schema.String("Furniture keyword or defName."), "Replaces the role's default furniture (max 12). [] = no furniture.", 12))
                        .Build(), "Rooms of the building (1-" + MaxRooms + "). The planner may rotate rooms; width/height are the two inner sizes.", MaxRooms), true)
                    .Prop("near", Schema.String("Where to build: 'colony' (default: right next to the existing base), 'camera' (where the player is looking), " +
                                                "'x,z' map coordinates, or a pawn/thing id or name."))
                    .Prop("x", Schema.Integer("Optional exact south-west corner x of the whole block (then z too). Only when the player picked the exact spot."))
                    .Prop("z", Schema.Integer("Optional exact south-west corner z of the whole block."))
                    .Prop("layout", Schema.Enum("auto (default: one row for 1-2 rooms, corridor for 3+), corridor (two rows of rooms along a 1-cell hallway, " +
                                                "best in hot/cold biomes), back_to_back (two rows sharing their back wall, doors outside), row (one row, doors on one side).",
                                                "auto", "corridor", "back_to_back", "row"))
                    .Prop("wall_stuff", Schema.String("Wall material (e.g. WoodLog, Steel, BlocksGranite). Default: the one you have most of."))
                    .Prop("furniture_stuff", Schema.String("Material for furniture that needs one (default: the one you have most of)."))
                    .Prop("door_style", Schema.Enum("door (default), autodoor (faster, needs power and research) or ornate.", "door", "autodoor", "ornate"))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = Plan(a, out var plan, true); return PreviewOrProblem(err, () => Describe(plan)); },
                Execute = (ctx, a) => Build(ctx, a)
            });
        }

        // ---------------- requests and local layout ----------------
        sealed class RoomReq
        {
            public int n;                     // 1-based number (ASCII digit)
            public RoleInfo role;
            public int a, b;                  // inner sizes
            public readonly List<ThingDef> furniture = new List<ThingDef>();
            public ThingDef cooler;
            public readonly List<string> skipped = new List<string>();   // model-facing reasons
        }

        sealed class LRoom
        {
            public RoomReq req;
            public CellRect outer, inner;
            public readonly List<IntVec3> doors = new List<IntVec3>();   // all doors on its walls (corridor, outside, internal)
        }

        sealed class Layout
        {
            public string mode;
            public int w, h;
            public readonly List<LRoom> rooms = new List<LRoom>();
            public bool hasCorridor;
            public CellRect corrOuter, corrInner;
            public readonly List<SiteGrid.Exit> exits = new List<SiteGrid.Exit>();
            public bool allExits = true;
            public int maxExits = 1;
            public readonly List<IntVec3> internalDoors = new List<IntVec3>();
            public float score;

            static IntVec3 P(IntVec3 p, int w, int h, int k)
            {
                switch (k & 3)
                {
                    case 1: return new IntVec3(p.z, 0, w - 1 - p.x);
                    case 2: return new IntVec3(w - 1 - p.x, 0, h - 1 - p.z);
                    case 3: return new IntVec3(h - 1 - p.z, 0, p.x);
                    default: return p;
                }
            }

            static IntVec3 D(IntVec3 d, int k)
            {
                switch (k & 3)
                {
                    case 1: return new IntVec3(d.z, 0, -d.x);
                    case 2: return new IntVec3(-d.x, 0, -d.z);
                    case 3: return new IntVec3(-d.z, 0, d.x);
                    default: return d;
                }
            }

            static CellRect R(CellRect r, int w, int h, int k)
            {
                var a = P(new IntVec3(r.minX, 0, r.minZ), w, h, k);
                var b = P(new IntVec3(r.maxX, 0, r.maxZ), w, h, k);
                return CellRect.FromLimits(Math.Min(a.x, b.x), Math.Min(a.z, b.z), Math.Max(a.x, b.x), Math.Max(a.z, b.z));
            }

            // The same layout turned by k quarter turns (the site search tries all four).
            public Layout Rotated(int k)
            {
                var o = new Layout { mode = mode, w = (k & 1) == 1 ? h : w, h = (k & 1) == 1 ? w : h, hasCorridor = hasCorridor, allExits = allExits, maxExits = maxExits, score = score };
                foreach (var r in rooms)
                {
                    var nr = new LRoom { req = r.req, outer = R(r.outer, w, h, k), inner = R(r.inner, w, h, k) };
                    foreach (var d in r.doors) nr.doors.Add(P(d, w, h, k));
                    o.rooms.Add(nr);
                }
                if (hasCorridor) { o.corrOuter = R(corrOuter, w, h, k); o.corrInner = R(corrInner, w, h, k); }
                foreach (var e in exits) o.exits.Add(new SiteGrid.Exit { cell = P(e.cell, w, h, k), outward = D(e.outward, k) });
                foreach (var d in internalDoors) o.internalDoors.Add(P(d, w, h, k));
                return o;
            }

            public SiteGrid.Shape ToShape(int tag)
            {
                var s = new SiteGrid.Shape { w = w, h = h, allExitsRequired = allExits, maxExits = maxExits, tag = tag };
                var exitCells = new HashSet<IntVec3>(exits.Select(e => e.cell));
                foreach (var r in rooms)
                {
                    s.outers.Add(r.outer); s.inners.Add(r.inner);
                    foreach (var d in r.doors) if (!exitCells.Contains(d) && !s.doors.Contains(d)) s.doors.Add(d);
                }
                if (hasCorridor) { s.corridorIndex = s.outers.Count; s.outers.Add(corrOuter); s.inners.Add(corrInner); }
                s.exits.AddRange(exits);
                return s;
            }
        }

        sealed class Unit
        {
            public readonly List<RoomReq> members = new List<RoomReq>();
            public int group, first, area;
        }

        // Orientation of a room in a row of the given depth: the deeper side goes across the row when it fits
        // (least stretching). false = the room is deeper than the row in both orientations.
        static bool Fit(RoomReq r, int depth, out int along, out int d)
        {
            bool o1 = r.b <= depth, o2 = r.a <= depth;   // o1: along=a, depth=b; o2: along=b, depth=a
            along = d = 0;
            if (!o1 && !o2) return false;
            if (o1 && (!o2 || r.b >= r.a)) { along = r.a; d = r.b; }
            else { along = r.b; d = r.a; }
            return true;
        }

        static int UnitLen(Unit u, int depth, out int waste)
        {
            waste = 0;
            int len = 0;
            foreach (var m in u.members)
            {
                if (!Fit(m, depth, out int along, out int d)) return -1;
                len += along + 1;
                waste += (depth - d) * along;
            }
            return len;
        }

        static List<Unit> MakeUnits(List<RoomReq> reqs)
        {
            var units = new List<Unit>();
            var kitchen = reqs.FirstOrDefault(r => r.role.id == "kitchen");
            var freezer = reqs.FirstOrDefault(r => r.role.id == "freezer");
            foreach (var r in reqs)
            {
                if (kitchen != null && freezer != null && r == kitchen) continue;   // joins the freezer's unit
                var u = new Unit { group = r.role.group, first = r.n };
                u.members.Add(r);
                if (r == freezer && kitchen != null) { u.members.Add(kitchen); u.first = Math.Min(r.n, kitchen.n); }
                u.area = u.members.Sum(m => m.a * m.b);
                units.Add(u);
            }
            return units;
        }

        static Layout BestLayout(List<RoomReq> reqs, string mode)
        {
            var units = MakeUnits(reqs);
            var dims = reqs.SelectMany(r => new[] { r.a, r.b }).Distinct().OrderBy(v => v).ToList();
            string m = mode;
            if (m == "auto") m = reqs.Count <= 2 ? "row" : "corridor";
            if (reqs.Count == 1) m = "row";
            Layout best = null;
            void Consider(Layout l) { if (l != null && (best == null || l.score < best.score)) best = l; }
            if (m == "row") foreach (var d in dims) Consider(Arrange(units, "row", d, 0));
            else
                foreach (var dA in dims)
                    foreach (var dB in dims)
                        if (dB <= dA) Consider(Arrange(units, m, dA, dB));
            if (best == null && m != "row") foreach (var d in dims) Consider(Arrange(units, "row", d, 0));
            return best;
        }

        static Layout Arrange(List<Unit> units, string mode, int dA, int dB)
        {
            bool two = mode != "row";
            var rowA = new List<Unit>();
            var rowB = new List<Unit>();
            int lenA = 1, lenB = 1, waste = 0;
            foreach (var u in units.OrderByDescending(x => x.area).ThenBy(x => x.first))
            {
                int la = UnitLen(u, dA, out int wa);
                int lb = -1, wb = 0;
                if (two) lb = UnitLen(u, dB, out wb);
                if (la < 0 && lb < 0) return null;
                float costA = la < 0 ? float.MaxValue : Math.Max(lenA + la, lenB) + 0.3f * wa;
                float costB = lb < 0 ? float.MaxValue : Math.Max(lenA, lenB + lb) + 0.3f * wb;
                if (costA <= costB) { rowA.Add(u); lenA += la; waste += wa; }
                else { rowB.Add(u); lenB += lb; waste += wb; }
            }
            if (mode == "back_to_back" && rowB.Count == 0) return null;
            rowA = rowA.OrderBy(u => u.group).ThenBy(u => u.first).ToList();
            rowB = rowB.OrderBy(u => u.group).ThenBy(u => u.first).ToList();
            // kitchen + freezer pair: with the dining room in the same row the order is freezer | kitchen | dining;
            // with the dining room across the corridor the kitchen goes first so it faces the dining room
            foreach (var row in new[] { rowA, rowB })
            {
                var pair = row.FirstOrDefault(u => u.members.Count == 2);
                if (pair == null) continue;
                bool diningHere = row.Any(u => u.members.Any(m => m.role.id == "dining"));
                bool diningThere = (row == rowA ? rowB : rowA).Any(u => u.members.Any(m => m.role.id == "dining"));
                bool kitchenFirst = !diningHere && diningThere;
                pair.members.Sort((x, y) => (x.role.id == "kitchen") == kitchenFirst ? -1 : (y.role.id == "kitchen") == kitchenFirst ? 1 : 0);
            }

            var lay = new Layout { mode = mode };
            // z ranges (outer, walls included): row B at the bottom, then the corridor, then row A
            int aMinZ, bMinZ = 0;
            if (mode == "corridor")
            {
                if (rowB.Count > 0) { lay.corrOuter = CellRect.FromLimits(0, dB + 1, 0, dB + 3); aMinZ = dB + 3; }
                else { lay.corrOuter = CellRect.FromLimits(0, 0, 0, 2); aMinZ = 2; }
                lay.hasCorridor = true;
            }
            else if (mode == "back_to_back") aMinZ = dB + 1;
            else aMinZ = 0;

            var placedA = PlaceRow(rowA, dA, aMinZ);
            var placedB = rowB.Count > 0 ? PlaceRow(rowB, dB, bMinZ) : new List<LRoom>();
            int endA = placedA.Count > 0 ? placedA[placedA.Count - 1].outer.maxX : 0;
            int endB = placedB.Count > 0 ? placedB[placedB.Count - 1].outer.maxX : 0;
            // close a small gap at the end of the shorter row by making its last room a little longer
            if (placedA.Count > 0 && placedB.Count > 0 && endA != endB && Math.Abs(endA - endB) <= 3)
            {
                var shortRow = endA < endB ? placedA : placedB;
                int gap = Math.Abs(endA - endB);
                var last = shortRow[shortRow.Count - 1];
                waste += gap * last.inner.Height;
                last.outer = CellRect.FromLimits(last.outer.minX, last.outer.minZ, last.outer.maxX + gap, last.outer.maxZ);
                last.inner = last.outer.ContractedBy(1);
                endA = endB = Math.Max(endA, endB);
            }
            int L = Math.Max(endA, endB) + 1;
            lay.rooms.AddRange(placedB);
            lay.rooms.AddRange(placedA);
            lay.w = L;
            lay.h = (placedA.Count > 0 ? placedA[0].outer.maxZ : lay.corrOuter.maxZ) + 1;
            if (lay.hasCorridor)
            {
                lay.corrOuter = CellRect.FromLimits(0, lay.corrOuter.minZ, L - 1, lay.corrOuter.maxZ);
                lay.corrInner = lay.corrOuter.ContractedBy(1);
            }

            // doors
            var freezer = lay.rooms.FirstOrDefault(r => r.req.role.id == "freezer");
            var kitchen = lay.rooms.FirstOrDefault(r => r.req.role.id == "kitchen");
            LRoom pairedFreezer = null;
            if (freezer != null && kitchen != null && freezer.outer.minZ == kitchen.outer.minZ &&
                (freezer.outer.maxX == kitchen.outer.minX || kitchen.outer.maxX == freezer.outer.minX))
            {
                int mid = freezer.inner.minZ + (Math.Min(freezer.inner.Height, kitchen.inner.Height) - 1) / 2;
                var d = new IntVec3(freezer.outer.maxX == kitchen.outer.minX ? freezer.outer.maxX : freezer.outer.minX, 0, mid);
                freezer.doors.Add(d); kitchen.doors.Add(d); lay.internalDoors.Add(d);
                pairedFreezer = freezer;
            }
            foreach (var r in lay.rooms)
            {
                int xmid = r.inner.minX + (r.inner.Width - 1) / 2;
                bool inA = placedA.Contains(r);
                if (mode == "corridor")
                {
                    r.doors.Add(new IntVec3(xmid, 0, inA ? r.outer.minZ : r.outer.maxZ));
                }
                else
                {
                    if (r == pairedFreezer) continue;   // reached through the kitchen; keeps the cold in
                    bool north = mode == "back_to_back" && inA;
                    var d = new IntVec3(xmid, 0, north ? r.outer.maxZ : r.outer.minZ);
                    r.doors.Add(d);
                    lay.exits.Add(new SiteGrid.Exit { cell = d, outward = north ? IntVec3.North : IntVec3.South });
                }
            }
            if (mode == "corridor")
            {
                int zc = lay.corrInner.minZ;
                lay.exits.Add(new SiteGrid.Exit { cell = new IntVec3(0, 0, zc), outward = IntVec3.West });
                lay.exits.Add(new SiteGrid.Exit { cell = new IntVec3(L - 1, 0, zc), outward = IntVec3.East });
                lay.allExits = false;
                lay.maxExits = L >= 12 ? 2 : 1;
            }

            // score: walls (material + work), corridor floor, stretched floor, footprint, very long thin blocks
            var grid = new byte[lay.w * lay.h];
            void PaintRect(CellRect outer, CellRect inner)
            {
                foreach (var c in outer)
                {
                    int i = c.z * lay.w + c.x;
                    if (inner.Contains(c)) grid[i] = 2;
                    else if (grid[i] == 0) grid[i] = 1;
                }
            }
            foreach (var r in lay.rooms) PaintRect(r.outer, r.inner);
            if (lay.hasCorridor) PaintRect(lay.corrOuter, lay.corrInner);
            int walls = grid.Count(v => v == 1);
            int corr = lay.hasCorridor ? lay.corrInner.Area : 0;
            lay.score = walls + corr * 0.6f + waste + 0.04f * lay.w * lay.h + 0.5f * Math.Max(0, Math.Max(lay.w, lay.h) - 3 * Math.Min(lay.w, lay.h));
            return lay;
        }

        static List<LRoom> PlaceRow(List<Unit> row, int depth, int minZ)
        {
            var res = new List<LRoom>();
            int x = 0;
            foreach (var u in row)
            {
                foreach (var m in u.members)
                {
                    Fit(m, depth, out int along, out _);
                    var outer = CellRect.FromLimits(x, minZ, x + along + 1, minZ + depth + 1);
                    res.Add(new LRoom { req = m, outer = outer, inner = outer.ContractedBy(1) });
                    x += along + 1;
                }
            }
            return res;
        }

        // ---------------- world plan ----------------
        const int K_Wall = 1, K_Door = 2, K_Corridor = 3, K_Room = 10;

        sealed class WRoom
        {
            public RoomReq req;
            public CellRect outer, inner;
            public readonly List<IntVec3> doors = new List<IntVec3>();
            public readonly List<BlueprintPlacer.Item> furniture = new List<BlueprintPlacer.Item>();
            public BlueprintPlacer.Item cooler;
        }

        sealed class BlockPlan
        {
            public Map map;
            public CellRect bounds;
            public string mode;
            public bool corridorEastWest;
            public readonly List<WRoom> rooms = new List<WRoom>();
            public CellRect corridor;
            public bool hasCorridor;
            public readonly List<IntVec3> exits = new List<IntVec3>();
            public ThingDef wallStuff, doorDef, doorStuff;
            public readonly List<BlueprintPlacer.Item> shell = new List<BlueprintPlacer.Item>();
            public readonly Dictionary<IntVec3, int> kinds = new Dictionary<IntVec3, int>();
            public readonly HashSet<IntVec3> reusedCells = new HashSet<IntVec3>();
            public readonly HashSet<IntVec3> keptDoorCells = new HashSet<IntVec3>();
            public int keptDoors => keptDoorCells.Count;
            public bool autoPlaced;
            public readonly List<string> notes = new List<string>();
            public readonly List<string> shortages = new List<string>();
            public readonly List<string> playerShortages = new List<string>();
            public IEnumerable<BlueprintPlacer.Item> ToPlace => shell.Concat(rooms.Where(r => r.cooler != null).Select(r => r.cooler)).Concat(rooms.SelectMany(r => r.furniture));
            public int FurnitureCount => rooms.Sum(r => r.furniture.Count + (r.cooler != null ? 1 : 0));
        }

        static IntVec3 InsideOf(IntVec3 door, CellRect inner)
        {
            for (int i = 0; i < 4; i++)
            {
                var n = door + GenAdj.CardinalDirections[i];
                if (inner.Contains(n)) return n;
            }
            return IntVec3.Invalid;
        }

        // Turns a scored spot into blueprints. Returns a model-facing reason when this spot doesn't work after all.
        static string Realize(BlockPlan plan, Layout lay, SiteGrid.Candidate cand, SiteGrid grid, ThingDef furnStuff, bool requireCoolers)
        {
            var map = plan.map;
            plan.bounds = cand.Bounds;
            plan.mode = lay.mode;
            plan.rooms.Clear(); plan.shell.Clear(); plan.kinds.Clear(); plan.reusedCells.Clear(); plan.exits.Clear(); plan.keptDoorCells.Clear();
            var kinds = plan.kinds;
            for (int i = 0; i < lay.rooms.Count; i++)
            {
                var lr = lay.rooms[i];
                var wr = new WRoom { req = lr.req, outer = cand.World(lr.outer), inner = cand.World(lr.inner) };
                foreach (var d in lr.doors) wr.doors.Add(cand.World(d));
                plan.rooms.Add(wr);
                foreach (var c in wr.outer.EdgeCells) if (!kinds.ContainsKey(c)) kinds[c] = K_Wall;
                foreach (var c in wr.inner) kinds[c] = K_Room + lr.req.n - 1;
            }
            plan.hasCorridor = lay.hasCorridor;
            if (lay.hasCorridor)
            {
                plan.corridor = cand.World(lay.corrInner);
                plan.corridorEastWest = plan.corridor.Width >= plan.corridor.Height;
                foreach (var c in cand.World(lay.corrOuter).EdgeCells) if (!kinds.ContainsKey(c)) kinds[c] = K_Wall;
                foreach (var c in plan.corridor) kinds[c] = K_Corridor;
            }
            foreach (var r in plan.rooms) foreach (var d in r.doors) kinds[d] = K_Door;
            foreach (var e in cand.exits) { kinds[e.cell] = K_Door; plan.exits.Add(e.cell); }

            // shell: walls and doors; existing walls, rock and doors stay
            foreach (var kv in kinds.OrderBy(k => k.Key.z).ThenBy(k => k.Key.x))
            {
                var c = kv.Key;
                if (kv.Value != K_Wall && kv.Value != K_Door) continue;
                if (grid.IsExistingDoor(c)) { plan.reusedCells.Add(c); plan.keptDoorCells.Add(c); continue; }
                if (kv.Value == K_Wall && grid.IsSolid(c)) { plan.reusedCells.Add(c); continue; }
                if (kv.Value == K_Door && grid.IsSolid(c)) return "a door would sit on rock or an existing wall at " + CellText(c);
                bool door = kv.Value == K_Door;
                plan.shell.Add(new BlueprintPlacer.Item { def = door ? (BuildableDef)plan.doorDef : ThingDefOf.Wall, stuff = door ? plan.doorStuff : plan.wallStuff, cell = c, rot = Rot4.North });
            }

            // coolers go into an outer wall of their room (replacing that wall piece)
            foreach (var r in plan.rooms)
            {
                if (r.req.cooler == null) continue;
                var it = RoomFurnisher.PlanCooler(map, r.req.cooler, r.outer, r.doors, c => !kinds.ContainsKey(c), grid.CanBeInside,
                                                  c => kinds.TryGetValue(c, out int k) && k == K_Wall && !plan.reusedCells.Contains(c));
                if (it == null)
                {
                    if (requireCoolers) return "no outer wall with open ground behind it for the " + r.req.role.id + "'s cooler";
                    r.req.skipped.Add(Label(r.req.cooler) + " (no free outer wall with open ground behind it)");
                    continue;
                }
                plan.shell.RemoveAll(s => s.cell == it.cell);
                r.cooler = it;
            }

            foreach (var it in plan.shell)
            {
                var rep = BlueprintPlacer.Check(it, map);
                if (!rep.Accepted) return Label(it.def) + " at " + CellText(it.cell) + ": " + (string.IsNullOrEmpty(rep.Reason) ? "can't be placed" : Strip(rep.Reason));
            }

            // the entrance has to connect to the rest of the colony
            try
            {
                if (map.mapPawns.FreeColonistsSpawnedCount > 0 && cand.exits.Count > 0 &&
                    !cand.exits.Any(e => map.reachability.CanReachColony(e.cell + e.outward)))
                    return "colonists can't reach the entrance there";
            }
            catch (Exception e) { LogOnce("room block reach", e); }

            // furniture per room
            var internalDoors = new HashSet<IntVec3>(lay.internalDoors.Select(cand.World));
            foreach (var r in plan.rooms)
            {
                var insides = new List<IntVec3>();
                foreach (var d in r.doors) { var i = InsideOf(d, r.inner); if (i.IsValid) insides.Add(i); }
                foreach (var c in r.outer.EdgeCells)
                    if (grid.IsExistingDoor(c)) { var i = InsideOf(c, r.inner); if (i.IsValid) insides.Add(i); }
                var keep = new List<IntVec3>(insides);
                if (r.cooler != null) keep.Add(r.cooler.cell - r.cooler.rot.FacingCell);
                // the main door is the one onto the corridor/outside, not the kitchen-freezer door
                var main = IntVec3.Invalid;
                foreach (var d in r.doors)
                {
                    if (internalDoors.Contains(d) && r.doors.Count > 1) continue;
                    main = InsideOf(d, r.inner);
                    if (main.IsValid) break;
                }
                if (!main.IsValid && insides.Count > 0) main = insides[0];
                var skipped = new List<string>();
                RoomFurnisher.Place(map, r.inner, main, keep, r.req.furniture, furnStuff, r.furniture, skipped, false, r.inner.Width + "x" + r.inner.Height);
                foreach (var s in skipped) r.req.skipped.Add(s + " (did not fit)");
            }
            return null;
        }

        // ---------------- planning ----------------
        static ToolResult Plan(JsonValue a, out BlockPlan plan, bool forPreview)
        {
            plan = new BlockPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.map = map;
            if (GodModeBlocks(out var gfail)) return gfail;

            var roomArgs = Items(a["rooms"]);
            if (roomArgs.Count == 0) return Invalid("rooms must list at least one {role}.");
            if (roomArgs.Count > MaxRooms) return Invalid("At most " + MaxRooms + " rooms per call; plan a second block for the rest.");

            if (!BlueprintPlacer.CanPlayerBuild(ThingDefOf.Wall, out var why) || !BlueprintPlacer.CanPlayerBuild(ThingDefOf.Door, out why)) return Invalid(why);
            ThingDef reqWall = null, reqFurn = null;
            if (a.Has("wall_stuff")) { reqWall = BlueprintPlacer.FindStuff(a.GetString("wall_stuff"), out var e1); if (reqWall == null) return NotFound(e1); }
            if (a.Has("furniture_stuff")) { reqFurn = BlueprintPlacer.FindStuff(a.GetString("furniture_stuff"), out var e2); if (reqFurn == null) return NotFound(e2); }
            plan.wallStuff = BlueprintPlacer.PickStuff(ThingDefOf.Wall, map, reqWall, out var serr);
            if (plan.wallStuff == null) return Invalid(serr ?? "No material for walls.");

            // door style
            string style = (a.GetString("door_style") ?? "door").Trim().ToLowerInvariant();
            plan.doorDef = ThingDefOf.Door;
            if (style == "autodoor" || style == "ornate")
            {
                var d = DefDatabase<ThingDef>.GetNamedSilentFail(style == "autodoor" ? "Autodoor" : "OrnateDoor");
                string dwhy = null;
                if (d != null && BlueprintPlacer.CanPlayerBuild(d, out dwhy)) plan.doorDef = d;
                else plan.notes.Add("simple doors instead of " + style + (d == null ? " (not in this game)" : " (" + dwhy + ")"));
            }
            else if (style != "door") return Invalid("door_style must be door, autodoor or ornate.");
            plan.doorStuff = !plan.doorDef.MadeFromStuff ? null
                : GenStuff.AllowedStuffsFor(plan.doorDef).Contains(plan.wallStuff) ? plan.wallStuff : BlueprintPlacer.PickStuff(plan.doorDef, map, null, out _);
            if (plan.doorDef.MadeFromStuff && plan.doorStuff == null) return Invalid("No material for " + Label(plan.doorDef) + ".");

            // rooms
            var reqs = new List<RoomReq>();
            int n = 0;
            foreach (var ra in roomArgs)
            {
                n++;
                var role = FindRole(ra.IsObject ? ra.GetString("role") : ra.AsString());
                if (role == null) return Invalid("Room " + n + ": role must be one of " + string.Join(", ", Roles.Select(r => r.id)) + ".");
                var req = new RoomReq { n = n, role = role, a = role.a, b = role.b };
                if (ra.IsObject)
                {
                    bool hw = TryGetInt(ra, "width", out int w), hh = TryGetInt(ra, "height", out int h);
                    if (hw) req.a = w;
                    if (hh) req.b = h;
                    if ((hw && (w < 2 || w > 15)) || (hh && (h < 2 || h > 15))) return Invalid("Room " + n + " (" + role.id + "): width and height are inner sizes of 2-15 cells.");
                }
                bool explicitFurniture = ra.IsObject && ra.Has("furniture");
                var keys = explicitFurniture ? Items(ra["furniture"]).Take(12).Select(v => v.AsString()).ToList() : role.furniture.ToList();
                foreach (var k in keys)
                {
                    var def = RoomFurnisher.Resolve(k, map, out var ferr, out bool locked);
                    if (def == null)
                    {
                        if (explicitFurniture && !locked) return NotFound("Room " + n + " (" + role.id + "), furniture '" + k + "': " + ferr);
                        req.skipped.Add(Strip(ferr ?? k));
                        continue;
                    }
                    if (RoomFurnisher.IsCooler(def)) { req.cooler = def; continue; }
                    if (def.Size.x > 15 || def.Size.z > 15) return Invalid("Room " + n + ": " + Label(def) + " is too big for a room.");
                    req.furniture.Add(def);
                }
                reqs.Add(req);
            }

            string mode = (a.GetString("layout") ?? "auto").Trim().ToLowerInvariant().Replace('-', '_');
            if (mode != "auto" && mode != "corridor" && mode != "back_to_back" && mode != "row") return Invalid("layout must be auto, corridor, back_to_back or row.");
            var layout = BestLayout(reqs, mode);
            if (layout == null) return Invalid("Could not arrange these rooms. Use fewer or smaller rooms.");
            if (layout.w > 70 || layout.h > 70) return Invalid("That block would be " + layout.w + "x" + layout.h + " cells, too big for one plan. Split it into two plan_rooms calls.");

            // where
            IntVec3? fixedAt = null;
            if (a.Has("x") || a.Has("z"))
            {
                if (!TryGetInt(a, "x", out int fx) || !TryGetInt(a, "z", out int fz)) return Invalid("Give both x and z (numbers) for an exact spot, or leave both out.");
                fixedAt = new IntVec3(fx, 0, fz);
            }
            IntVec3 origin;
            bool explicitNear = false;
            if (fixedAt.HasValue) origin = new IntVec3(fixedAt.Value.x + layout.w / 2, 0, fixedAt.Value.z + layout.h / 2);
            else if (!SiteGrid.TryResolveNear(a["near"], map, out origin, out explicitNear, out var nerr)) return NotFound(nerr);
            if (!origin.InBounds(map)) origin = map.Center;

            var shapes = new List<SiteGrid.Shape>();
            var turned = new Layout[4];
            for (int k = 0; k < 4; k++) { turned[k] = layout.Rotated(k); shapes.Add(turned[k].ToShape(k)); }
            int radius = Math.Max(layout.w, layout.h) + (explicitNear ? 42 : 58);
            var grid = SiteGrid.Build(map, origin, radius);

            var tries = new List<SiteGrid.Candidate>();
            if (!fixedAt.HasValue && SiteGrid.Recall(ToolName, a, map, out int mt, out int mx, out int mz))
            {
                var again = grid.Evaluate(shapes[mt & 3], mx, mz, origin, 1f);
                if (again != null) tries.Add(again);
            }
            tries.AddRange(grid.Search(shapes, origin, explicitNear ? 1.5f : 1f, explicitNear ? 40f : 55f, 16, fixedAt));
            if (tries.Count == 0)
            {
                if (fixedAt.HasValue)
                    return Invalid("The block (" + layout.w + "x" + layout.h + " cells) does not fit with its south-west corner at " + CellText(fixedAt.Value) + ": " +
                                   grid.Explain(shapes[0], fixedAt.Value.x, fixedAt.Value.z) + ". Leave x/z out to let the planner search a spot.");
                return NotFound("No free spot for a " + layout.w + "x" + layout.h + " block near " + CellText(origin) + " (needs flat buildable ground without zones, " +
                                "buildings or water). Try fewer or smaller rooms, another 'near', or clear the area first.");
            }
            string lastProblem = null;
            SiteGrid.Candidate chosen = null;
            // first pass: every cooler needs a spot in an outer wall; if no spot allows that, build without the cooler
            for (int pass = 0; pass < 2 && chosen == null; pass++)
            {
                if (pass == 1 && !reqs.Any(r => r.cooler != null)) break;
                string passProblem = null;   // the reason the best spot of this pass failed
                foreach (var cand in tries.Take(12))
                {
                    foreach (var r in reqs) r.skipped.RemoveAll(s => s.EndsWith("(did not fit)") || s.EndsWith("behind it)"));
                    var problem = Realize(plan, turned[cand.shape.tag & 3], cand, grid, reqFurn, pass == 0);
                    if (problem == null) { chosen = cand; break; }
                    if (passProblem == null) passProblem = problem;
                }
                if (chosen == null && passProblem != null) lastProblem = passProblem;
            }
            if (chosen == null) return Invalid("The best spots near " + CellText(origin) + " did not work (" + lastProblem + "). Try another 'near' or fewer rooms.");
            plan.autoPlaced = !fixedAt.HasValue;
            SiteGrid.Remember(ToolName, a, map, chosen);

            BlueprintPlacer.Shortages(plan.ToPlace, map, plan.shortages, plan.playerShortages);
            if (forPreview)
            {
                try { HighlightService.Add(new GlobalTargetInfo(plan.bounds.CenterCell, map), plan.kinds.Keys.ToList(), map, 40f); }
                catch (Exception e) { LogOnce("room block highlight", e); }
            }
            return null;
        }

        // ---------------- preview / result ----------------
        static string RoleLabel(string id) => Tx("Role_" + id);

        static string RoomList(BlockPlan plan)
        {
            var groups = new List<KeyValuePair<string, int>>();
            foreach (var r in plan.rooms.OrderBy(r => r.req.n))
            {
                int i = groups.FindIndex(g => g.Key == r.req.role.id);
                if (i >= 0) groups[i] = new KeyValuePair<string, int>(groups[i].Key, groups[i].Value + 1);
                else groups.Add(new KeyValuePair<string, int>(r.req.role.id, 1));
            }
            return string.Join(", ", groups.Select(g => g.Value > 1 ? Tx("RoleCount", g.Value, RoleLabel(g.Key)) : RoleLabel(g.Key)));
        }

        static string Describe(BlockPlan plan)
        {
            var corner = CellText(new IntVec3(plan.bounds.minX, 0, plan.bounds.minZ));
            var s = plan.rooms.Count == 1
                ? Tx("PreviewRoomBlockSingle", plan.bounds.Width, plan.bounds.Height, corner, RoomList(plan), Label(plan.wallStuff))
                : Tx("PreviewRoomBlock", plan.rooms.Count, plan.bounds.Width, plan.bounds.Height, corner, RoomList(plan), Label(plan.wallStuff));
            int f = plan.FurnitureCount;
            if (f > 0) s += " " + Tx("PreviewRoomBlockFurniture", f);
            if (plan.autoPlaced) s += " " + Tx("PreviewSpotShown");
            if (plan.playerShortages.Count > 0) s += " " + string.Join(" ", plan.playerShortages);
            return s;
        }

        static List<string> Ascii(BlockPlan plan)
        {
            var glyph = new Dictionary<IntVec3, char>();
            foreach (var r in plan.rooms)
            {
                foreach (var it in r.furniture)
                {
                    char g = RoomFurnisher.Glyph(it.def as ThingDef);
                    foreach (var c in it.Rect) glyph[c] = g;
                }
                if (r.cooler != null) glyph[r.cooler.cell] = 'K';
            }
            var rows = new List<string>();
            var b = plan.bounds;
            var sb = new StringBuilder();
            for (int z = b.maxZ; z >= b.minZ; z--)
            {
                sb.Length = 0;
                for (int x = b.minX; x <= b.maxX; x++)
                {
                    var c = new IntVec3(x, 0, z);
                    if (glyph.TryGetValue(c, out char g)) { sb.Append(g); continue; }
                    if (!plan.kinds.TryGetValue(c, out int k)) { sb.Append(' '); continue; }
                    if (plan.keptDoorCells.Contains(c)) sb.Append('+');
                    else if (k == K_Wall) sb.Append(plan.reusedCells.Contains(c) ? '%' : '#');
                    else if (k == K_Door) sb.Append('+');
                    else if (k == K_Corridor) sb.Append(':');
                    else sb.Append((char)('0' + (k - K_Room + 1) % 10));
                }
                rows.Add(sb.ToString().TrimEnd());
            }
            return rows;
        }

        const string Legend = "# new wall, % existing wall/rock kept, + door, : corridor, digit = floor of room n, B bed, T table, c chair, L light, " +
                              "S stove, W workbench, R research bench, H shelf, K cooler, e end table, d dresser, F other furniture. North is up, x grows to the right.";

        static string LayoutText(BlockPlan plan)
        {
            if (plan.mode == "corridor") return "rooms in rows along a corridor running " + (plan.corridorEastWest ? "east-west" : "north-south");
            if (plan.mode == "back_to_back") return "two rows back to back, doors outside";
            return plan.rooms.Count == 1 ? "single room" : "rooms side by side in one row";
        }

        static List<string> FollowUps(BlockPlan plan)
        {
            var todo = new List<string>();
            foreach (var r in plan.rooms)
            {
                string id = r.req.role.id;
                string rect = r.inner.minX + "," + r.inner.minZ + "," + r.inner.maxX + "," + r.inner.maxZ;
                if (id == "storage" || id == "freezer") todo.Add("stockpile zone for the " + id + " (create_zone stockpile rect " + rect + (id == "freezer" ? ", food only" : "") + ")");
                if (id == "prison") todo.Add("set the prison beds for prisoners once they are built");
                if (id == "freezer" && r.cooler == null)
                    todo.Add("the freezer has no cooler yet" + (r.req.skipped.FirstOrDefault(s => s.IndexOf("ooler", StringComparison.OrdinalIgnoreCase) >= 0) is string why ? " (" + why.TrimEnd('.', ' ') + ")" : "") +
                             "; it needs one in an outer wall");
            }
            var powered = plan.ToPlace.Select(i => i.def as ThingDef).Where(RoomFurnisher.NeedsPower).Select(d => Label(d)).Distinct().ToList();
            if (powered.Count > 0 && !RoomFurnisher.HasPower(plan.map)) todo.Add("needs electricity (no generator yet): " + string.Join(", ", powered));
            else if (powered.Count > 0) todo.Add("connect to power: " + string.Join(", ", powered));
            return todo;
        }

        static ToolResult Build(ToolContext ctx, JsonValue a)
        {
            var err = Plan(a, out var plan, false);
            if (err != null) return err;
            var capacity = WorkCapacity.Check(ctx, plan.map, plan.ToPlace);
            if (capacity != null) return capacity;
            var map = plan.map;
            var placed = new List<BlueprintPlacer.Placed>();
            var ours = new HashSet<Thing>();
            foreach (var it in plan.ToPlace)
            {
                var rep = BlueprintPlacer.Check(it, map);
                Thing bp = null;
                var replaced = new List<BlueprintPlacer.Memo>();
                if (rep.Accepted)
                {
                    try { bp = BlueprintPlacer.Place(it, map, replaced, ours); } catch (Exception e) { LogOnce("room block blueprint", e); }
                }
                if (bp == null)
                {
                    if (replaced.Count > 0) placed.Add(BlueprintPlacer.Record(it, map, replaced));
                    BlueprintPlacer.Remove(placed);
                    return ToolResult.Fail("failed", "Placing " + Label(it.def) + " at " + CellText(it.cell) + " failed" + (rep.Accepted ? "" : ": " + Strip(rep.Reason)) + "; nothing was placed.");
                }
                placed.Add(BlueprintPlacer.Record(it, map, replaced));
                ours.Add(bp);
            }

            var data = JsonValue.NewObject();
            data["rect"] = RectJson(plan.bounds);
            data["layout"] = JsonValue.Of(plan.mode);
            var rooms = JsonValue.NewArray();
            var lines = new List<string>();
            foreach (var r in plan.rooms.OrderBy(r => r.req.n))
            {
                var o = JsonValue.NewObject().Set("n", r.req.n).Set("role", r.req.role.id);
                o["inner"] = RectJson(r.inner);
                var doors = JsonValue.NewArray();
                foreach (var d in r.doors) doors.Add(Pos(d));
                o["doors"] = doors;
                var furn = r.furniture.Select(f => f.def.defName).ToList();
                if (r.cooler != null) furn.Add(r.cooler.def.defName);
                o["furniture"] = StrArray(furn);
                if (r.req.skipped.Count > 0) o["left_out"] = StrArray(r.req.skipped.Select(x => x.TrimEnd('.', ' ')).Distinct());
                rooms.Add(o);
                lines.Add(r.req.n + " " + r.req.role.id + " " + r.inner.Width + "x" + r.inner.Height);
            }
            data["rooms"] = rooms;
            var exits = JsonValue.NewArray();
            foreach (var e in plan.exits) exits.Add(Pos(e));
            data["entrances"] = exits;
            data["ascii"] = StrArray(Ascii(plan));
            data["legend"] = JsonValue.Of(Legend);
            var todo = FollowUps(plan);
            if (todo.Count > 0) data["todo"] = StrArray(todo);

            int reused = plan.reusedCells.Count;
            var text = new StringBuilder();
            text.Append("Planned ").Append(plan.rooms.Count).Append(plan.rooms.Count == 1 ? " room" : " rooms").Append(" as one block of ")
                .Append(plan.bounds.Width).Append("x").Append(plan.bounds.Height).Append(" cells at ").Append(RectText(plan.bounds))
                .Append(plan.autoPlaced ? " (spot chosen automatically)" : "").Append(": ").Append(LayoutText(plan))
                .Append(", ").Append(Label(plan.wallStuff)).Append(" walls, ").Append(placed.Count).Append(" blueprints");
            if (reused > 0) text.Append(", ").Append(reused).Append(" existing wall/rock cells reused").Append(plan.keptDoors > 0 ? " (existing door kept at " + string.Join(", ", plan.keptDoorCells.Select(CellText)) + ", it now opens into the corridor)" : "");
            text.Append(". Rooms (inner size): ").Append(string.Join("; ", lines)).Append(".");
            if (plan.exits.Count > 0) text.Append(" Entrance").Append(plan.exits.Count > 1 ? "s" : "").Append(": ").Append(string.Join(", ", plan.exits.Select(CellText))).Append(".");
            // the same reason (e.g. a piece of furniture that needs research) is named once with its room numbers
            var byReason = new List<KeyValuePair<string, List<int>>>();
            foreach (var r in plan.rooms.OrderBy(r => r.req.n))
                foreach (var why in r.req.skipped.Select(x => x.TrimEnd('.', ' ')).Distinct())
                {
                    int i = byReason.FindIndex(kv => kv.Key == why);
                    if (i < 0) byReason.Add(new KeyValuePair<string, List<int>>(why, new List<int> { r.req.n }));
                    else byReason[i].Value.Add(r.req.n);
                }
            if (byReason.Count > 0)
                text.Append(" Left out: ").Append(string.Join("; ", byReason.Take(8).Select(kv => kv.Key + " [room " + string.Join(", ", kv.Value) + "]"))).Append(".");
            if (plan.notes.Count > 0) text.Append(" Note: ").Append(string.Join("; ", plan.notes)).Append(".");
            if (plan.shortages.Count > 0) text.Append(" Warning: ").Append(string.Join("; ", plan.shortages)).Append(".");
            if (todo.Count > 0) text.Append(" Still to do: ").Append(string.Join("; ", todo)).Append(".");
            text.Append(" Colonists will build it; roofs appear automatically once the walls stand. The layout is in data.ascii - describe it to the player in a sentence.");

            var r2 = ToolResult.Success(text.ToString(), data);
            var corner = CellText(new IntVec3(plan.bounds.minX, 0, plan.bounds.minZ));
            r2.WithChange(plan.rooms.Count == 1 ? Tx("ChangeRoom", plan.bounds.Width, plan.bounds.Height, corner, placed.Count)
                                                : Tx("ChangeRoomBlock", plan.rooms.Count, plan.bounds.Width, plan.bounds.Height, corner, placed.Count));
            r2.WithUndo(() => BlueprintPlacer.Remove(placed), Tx("UndoBlueprints"));
            return r2;
        }
    }
}
