using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using UnityEngine;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // Site search for new buildings (plan_rooms, build_room, build_pen). Every cell around an origin is classified once
    // (blocked / reusable wall or rock / terrain / soft costs such as trees or rich soil), summed-area tables are
    // built from that, and then every position of a block shape is scored with a handful of rectangle sums.
    // MAIN THREAD.
    internal sealed class SiteGrid
    {
        // ---------------- shapes (shape-local cells, (0,0) = south-west corner of the bounding box) ----------------
        public sealed class Exit
        {
            public IntVec3 cell;       // a door cell on the outer wall
            public IntVec3 outward;    // unit step from the door to the outside
        }

        public sealed class Shape
        {
            public int w, h;
            public readonly List<CellRect> outers = new List<CellRect>();   // walls included (rooms, corridor)
            public readonly List<CellRect> inners = new List<CellRect>();   // same order as outers
            public readonly List<IntVec3> doors = new List<IntVec3>();      // doors that are always placed (inside the block)
            public readonly List<Exit> exits = new List<Exit>();            // doors to the outside
            public bool allExitsRequired = true;                             // false: choose 1..maxExits of them
            public int maxExits = 1;
            public int corridorIndex = -1;                                   // outers[i] that is a corridor: existing doors may stay in its walls
            public bool penFence;                                            // outline may reuse walls/rock/fences; inside stays open ground
            public int tag;                                                  // caller data (orientation / door side)
        }

        public sealed class Candidate
        {
            public Shape shape;
            public int ox, oz;                                  // world cell of the shape's (0,0)
            public float score;
            public readonly List<Exit> exits = new List<Exit>();  // chosen, world cells
            public int reuse;
            public IntVec3 World(IntVec3 local) => new IntVec3(local.x + ox, 0, local.z + oz);
            public CellRect World(CellRect r) => new CellRect(r.minX + ox, r.minZ + oz, r.Width, r.Height);
            public CellRect Bounds => new CellRect(ox, oz, shape.w, shape.h);
        }

        // ---------------- cell flags ----------------
        const int F_Blocked = 1;      // nothing new may go here (zone, building, blueprint, fog, map edge)
        const int F_Solid = 2;        // natural rock or a player wall/door (or its plan): fine as a wall cell, never inside
        const int F_NoHeavy = 4;      // terrain can't carry a wall
        const int F_NoMedium = 8;     // terrain can't carry floors/furniture (water, marsh, mud, soft sand, bridges)
        const int F_KeepOpen = 16;    // in front of an existing door or a workbench spot: no wall here
        const int F_Door = 32;        // an existing (or planned) player door
        const int F_PlayerWall = 64;  // a player wall/door or its plan (for "don't build a second wall right next to it")
        const int F_Fog = 128, F_Edge = 256, F_Zone = 512, F_Thing = 1024, F_Rock = 2048;
        const int F_Fence = 4096, F_FenceGate = 8192;

        public readonly Map map;
        readonly int rx, rz, rw, rh;     // region: world min corner + size
        readonly int[] flags;
        int[] sNoInterior, sNoWall, sSolid, sPlayerWall, sDoor;   // summed-area tables
        int[] sNoPenInterior, sNoPenWall, sPenBarrier, sFenceGate;
        double[] sCost;

        public CellRect Region => new CellRect(rx, rz, rw, rh);

        SiteGrid(Map map, CellRect region)
        {
            this.map = map;
            rx = region.minX; rz = region.minZ; rw = region.Width; rh = region.Height;
            flags = new int[rw * rh];
            var cost = new double[rw * rh];
            Classify(cost);
            BuildTables(cost);
        }

        void BuildTables(double[] cost)
        {
            int n = (rw + 1) * (rh + 1);
            sNoInterior = new int[n]; sNoWall = new int[n]; sSolid = new int[n]; sPlayerWall = new int[n]; sDoor = new int[n]; sCost = new double[n];
            sNoPenInterior = new int[n]; sNoPenWall = new int[n]; sPenBarrier = new int[n]; sFenceGate = new int[n];
            int w1 = rw + 1;
            for (int z = 0; z < rh; z++)
            {
                for (int x = 0; x < rw; x++)
                {
                    int f = flags[z * rw + x];
                    int ni = (f & (F_Blocked | F_Solid | F_Fence | F_NoMedium)) != 0 ? 1 : 0;
                    int nw = (f & (F_Blocked | F_Fence)) != 0 || ((f & F_Solid) == 0 && (f & (F_NoHeavy | F_KeepOpen)) != 0) ? 1 : 0;
                    int npi = (f & (F_Blocked | F_Solid | F_Fence | F_NoMedium)) != 0 ? 1 : 0;
                    int npw = (f & F_Blocked) != 0 || ((f & (F_Solid | F_Fence)) == 0 && (f & F_KeepOpen) != 0) ? 1 : 0;
                    int pb = (f & (F_Solid | F_Fence)) != 0 ? 1 : 0;
                    int fg = (f & F_FenceGate) != 0 ? 1 : 0;
                    int so = (f & F_Solid) != 0 ? 1 : 0;
                    int pw = (f & F_PlayerWall) != 0 ? 1 : 0;
                    int dr = (f & F_Door) != 0 ? 1 : 0;
                    int i = (z + 1) * w1 + (x + 1), up = z * w1 + (x + 1), left = (z + 1) * w1 + x, diag = z * w1 + x;
                    sNoInterior[i] = ni + sNoInterior[up] + sNoInterior[left] - sNoInterior[diag];
                    sNoWall[i] = nw + sNoWall[up] + sNoWall[left] - sNoWall[diag];
                    sSolid[i] = so + sSolid[up] + sSolid[left] - sSolid[diag];
                    sPlayerWall[i] = pw + sPlayerWall[up] + sPlayerWall[left] - sPlayerWall[diag];
                    sDoor[i] = dr + sDoor[up] + sDoor[left] - sDoor[diag];
                    sNoPenInterior[i] = npi + sNoPenInterior[up] + sNoPenInterior[left] - sNoPenInterior[diag];
                    sNoPenWall[i] = npw + sNoPenWall[up] + sNoPenWall[left] - sNoPenWall[diag];
                    sPenBarrier[i] = pb + sPenBarrier[up] + sPenBarrier[left] - sPenBarrier[diag];
                    sFenceGate[i] = fg + sFenceGate[up] + sFenceGate[left] - sFenceGate[diag];
                    sCost[i] = cost[z * rw + x] + sCost[up] + sCost[left] - sCost[diag];
                }
            }
        }

        // radius: how far around the origin cells are classified (the block itself must fit inside).
        public static SiteGrid Build(Map map, IntVec3 origin, int radius)
        {
            var region = CellRect.FromLimits(origin.x - radius, origin.z - radius, origin.x + radius, origin.z + radius);
            region.ClipInsideMap(map);
            return new SiteGrid(map, region);
        }

        static bool WallLike(ThingDef d) => d != null && d.passability == Traversability.Impassable && d.holdsRoof && d.category == ThingCategory.Building;
        static bool FenceLike(ThingDef d) => d != null && (d.defName == "Fence" || d.defName == "FenceGate");
        static bool FenceGate(ThingDef d) => d != null && d.defName == "FenceGate";

        void Classify(double[] cost)
        {
            TerrainDef rich = null;
            try { rich = TerrainDefOf.SoilRich; } catch { }
            Area home = null;
            try { home = map.areaManager?.Home; } catch { }
            var heavy = TerrainAffordanceDefOf.Heavy;
            var medium = TerrainAffordanceDefOf.Medium;
            for (int z = 0; z < rh; z++)
            {
                for (int x = 0; x < rw; x++)
                {
                    var c = new IntVec3(rx + x, 0, rz + z);
                    int f = 0;
                    double k = 0;
                    try
                    {
                        if (c.Fogged(map)) f |= F_Blocked | F_Fog;
                        if (c.InNoBuildEdgeArea(map)) f |= F_Blocked | F_Edge;
                        if (map.zoneManager.ZoneAt(c) != null) f |= F_Blocked | F_Zone;
                        var ed = c.GetEdifice(map);
                        if (ed != null)
                        {
                            if (ed.def.building != null && ed.def.building.isNaturalRock) f |= F_Solid | F_Rock;
                            else if (ed.Faction == Faction.OfPlayer && FenceLike(ed.def)) f |= F_Fence | F_PlayerWall | (FenceGate(ed.def) ? F_FenceGate : 0);
                            else if (ed.Faction == Faction.OfPlayer && ed.def.IsDoor) f |= F_Solid | F_Door | F_PlayerWall;
                            else if (ed.Faction == Faction.OfPlayer && WallLike(ed.def)) f |= F_Solid | F_PlayerWall;
                            else f |= F_Blocked | F_Thing;
                        }
                        var list = c.GetThingList(map);
                        for (int i = 0; i < list.Count; i++)
                        {
                            var t = list[i];
                            if (t == null || t == ed) continue;
                            if (t is Blueprint || t is Frame)
                            {
                                var bd = t.def.entityDefToBuild as ThingDef;
                                if (t.Faction == Faction.OfPlayer && !(t is Blueprint_Install) && FenceLike(bd))
                                {
                                    f |= F_Fence | F_PlayerWall;
                                    if (FenceGate(bd)) f |= F_FenceGate;
                                }
                                else if (t.Faction == Faction.OfPlayer && !(t is Blueprint_Install) && bd != null && (bd.IsDoor || WallLike(bd)))
                                {
                                    f |= F_Solid | F_PlayerWall;
                                    if (bd.IsDoor) f |= F_Door;
                                }
                                else f |= F_Blocked | F_Thing;
                                continue;
                            }
                            if (t is Plant p) { if (p.def.plant != null && p.def.plant.IsTree) k += 0.6; continue; }
                            if (t is Pawn) continue;
                            if (t.def.EverHaulable) { k += 0.15; continue; }
                            if (t.def.category == ThingCategory.Building && t.def.building != null && t.def.building.isEdifice) f |= F_Blocked | F_Thing;
                        }
                        var aff = c.GetAffordances(map);
                        if (aff == null || !aff.Contains(heavy)) f |= F_NoHeavy;
                        if (aff == null || !aff.Contains(medium)) f |= F_NoMedium;
                        var terr = c.GetTerrain(map);
                        if (terr != null && (terr == rich || terr.fertility >= 1.3f)) k += 0.3;   // good farmland
                        var roof = map.roofGrid.RoofAt(c);
                        if (roof != null) k += roof.isThickRoof ? 0.1 : 1.5;   // overhead mountain vs. someone's roof
                        if (home != null && home[c]) k -= 0.08;
                    }
                    catch (Exception e) { LogOnce("site classify", e); f |= F_Blocked | F_Thing; }
                    flags[z * rw + x] = f;
                    cost[z * rw + x] = k;
                }
            }
            // keep the space in front of existing doors and workbench spots open
            try
            {
                var region = Region;
                foreach (var b in map.listerBuildings.allBuildingsColonist)
                {
                    if (b == null || !b.Spawned) continue;
                    if (b.def.IsDoor)
                    {
                        for (int i = 0; i < 4; i++) MarkKeepOpen(b.Position + GenAdj.CardinalDirections[i], region);
                    }
                    else if (b.def.hasInteractionCell)
                    {
                        IntVec3 ic;
                        try { ic = b.InteractionCell; } catch { continue; }
                        MarkKeepOpen(ic, region);
                    }
                }
            }
            catch (Exception e) { LogOnce("site keep-open", e); }
        }

        void MarkKeepOpen(IntVec3 c, CellRect region)
        {
            if (!region.Contains(c)) return;
            int i = (c.z - rz) * rw + (c.x - rx);
            if ((flags[i] & F_Solid) == 0) flags[i] |= F_KeepOpen;
        }

        // ---------------- queries ----------------
        bool InRegion(IntVec3 c) => c.x >= rx && c.z >= rz && c.x < rx + rw && c.z < rz + rh;
        int Flags(IntVec3 c) => InRegion(c) ? flags[(c.z - rz) * rw + (c.x - rx)] : F_Blocked | F_Edge | F_NoHeavy | F_NoMedium;

        public bool IsSolid(IntVec3 c) => (Flags(c) & F_Solid) != 0;
        public bool IsExistingDoor(IntVec3 c) => (Flags(c) & F_Door) != 0;
        public bool CanBeInside(IntVec3 c) => (Flags(c) & (F_Blocked | F_Solid | F_Fence | F_NoMedium)) == 0;

        int Sum(int[] s, int x0, int z0, int x1, int z1)
        {
            x0 -= rx; x1 -= rx; z0 -= rz; z1 -= rz;
            int w1 = rw + 1;
            return s[(z1 + 1) * w1 + (x1 + 1)] - s[z0 * w1 + (x1 + 1)] - s[(z1 + 1) * w1 + x0] + s[z0 * w1 + x0];
        }

        double SumD(double[] s, int x0, int z0, int x1, int z1)
        {
            x0 -= rx; x1 -= rx; z0 -= rz; z1 -= rz;
            int w1 = rw + 1;
            return s[(z1 + 1) * w1 + (x1 + 1)] - s[z0 * w1 + (x1 + 1)] - s[(z1 + 1) * w1 + x0] + s[z0 * w1 + x0];
        }

        int Sum(int[] s, CellRect r, int ox, int oz) => Sum(s, r.minX + ox, r.minZ + oz, r.maxX + ox, r.maxZ + oz);

        // Scores the shape at world offset (ox, oz); null = not possible there. The bounding box plus a one-cell
        // margin must lie inside the classified region.
        public Candidate Evaluate(Shape s, int ox, int oz, IntVec3 origin, float distWeight)
        {
            if (ox - 1 < rx || oz - 1 < rz || ox + s.w >= rx + rw || oz + s.h >= rz + rh) return null;
            for (int i = 0; i < s.inners.Count; i++)
                if (Sum(s.penFence ? sNoPenInterior : sNoInterior, s.inners[i], ox, oz) > 0) return null;
            int reuse = 0;
            for (int i = 0; i < s.outers.Count; i++)
            {
                var noOutline = s.penFence ? sNoPenWall : sNoWall;
                if (Sum(noOutline, s.outers[i], ox, oz) - Sum(noOutline, s.inners[i], ox, oz) > 0) return null;
                // an existing door in a room's wall would turn the room into a passage to whatever is behind it
                if (!s.penFence && i != s.corridorIndex && Sum(sDoor, s.outers[i], ox, oz) - Sum(sDoor, s.inners[i], ox, oz) > 0) return null;
                reuse += Sum(s.penFence ? sPenBarrier : sSolid, s.outers[i], ox, oz);
            }
            for (int i = 0; i < s.doors.Count; i++)
            {
                var d = new IntVec3(s.doors[i].x + ox, 0, s.doors[i].z + oz);
                int f = Flags(d);
                if ((f & F_Solid) != 0 && (f & F_Door) == 0) return null;
            }
            var cand = new Candidate { shape = s, ox = ox, oz = oz };
            // exits: the door cell must not be rock/wall, the cell in front of it must be walkable ground
            List<Exit> usable = null;
            for (int i = 0; i < s.exits.Count; i++)
            {
                var e = s.exits[i];
                var d = new IntVec3(e.cell.x + ox, 0, e.cell.z + oz);
                int f = Flags(d);
                bool ok;
                if (s.penFence)
                {
                    bool blockedGate = (f & (F_Solid | F_Fence)) != 0 && (f & F_FenceGate) == 0;
                    int existingGates = 0;
                    for (int j = 0; j < s.outers.Count; j++)
                        existingGates += Sum(sFenceGate, s.outers[j], ox, oz) - Sum(sFenceGate, s.inners[j], ox, oz);
                    ok = !blockedGate && existingGates <= ((f & F_FenceGate) != 0 ? 1 : 0) &&
                         (Flags(d + e.outward) & (F_Blocked | F_Solid | F_Fence | F_NoMedium)) == 0 &&
                         (Flags(d - e.outward) & (F_Blocked | F_Solid | F_Fence | F_NoMedium)) == 0;
                }
                else ok = !((f & F_Solid) != 0 && (f & F_Door) == 0) && CanBeInside(d + e.outward);
                if (!ok) { if (s.allExitsRequired) return null; continue; }
                (usable ?? (usable = new List<Exit>())).Add(new Exit { cell = d, outward = e.outward });
            }
            if (usable == null) { if (s.exits.Count > 0) return null; usable = new List<Exit>(); }
            if (!s.allExitsRequired && usable.Count > 1)   // the entrance(s) closest to the colony
                usable = usable.OrderBy(e => (e.cell + e.outward).DistanceToSquared(origin)).Take(Math.Max(1, s.maxExits)).ToList();
            cand.exits.AddRange(usable);

            double cost = 0;
            for (int i = 0; i < s.outers.Count; i++)
            {
                var r = s.outers[i];
                cost += SumD(sCost, r.minX + ox, r.minZ + oz, r.maxX + ox, r.maxZ + oz);
            }
            // a second wall right next to an existing one wastes material and blocks the walkway: prefer sharing it
            int adj = Sum(sPlayerWall, ox - 1, oz - 1, ox + s.w, oz + s.h) - Sum(sPlayerWall, ox, oz, ox + s.w - 1, oz + s.h - 1);
            float cx = ox + (s.w - 1) / 2f, cz = oz + (s.h - 1) / 2f;
            float dist = Mathf.Sqrt((cx - origin.x) * (cx - origin.x) + (cz - origin.z) * (cz - origin.z));
            float exitBonus = 0f;
            if (cand.exits.Count > 0)
            {
                var o = cand.exits[0].cell + cand.exits[0].outward;
                exitBonus = (dist - o.DistanceTo(origin)) * 0.4f;   // the entrance should face the colony
            }
            cand.reuse = reuse;
            cand.score = -distWeight * dist + reuse * 1.0f - (float)cost - adj * 0.7f + exitBonus;
            return cand;
        }

        // Best candidates (highest score first). fixedAt: only this world offset is tried (x/z given by the model).
        public List<Candidate> Search(IList<Shape> shapes, IntVec3 origin, float distWeight, float maxDist, int keep, IntVec3? fixedAt = null)
        {
            var best = new List<Candidate>();
            void Offer(Candidate c)
            {
                if (c == null) return;
                if (best.Count >= keep && c.score <= best[best.Count - 1].score) return;
                int i = best.Count;
                while (i > 0 && best[i - 1].score < c.score) i--;
                best.Insert(i, c);
                if (best.Count > keep) best.RemoveAt(best.Count - 1);
            }
            foreach (var s in shapes)
            {
                if (fixedAt.HasValue) { Offer(Evaluate(s, fixedAt.Value.x, fixedAt.Value.z, origin, distWeight)); continue; }
                float hw = (s.w - 1) / 2f, hh = (s.h - 1) / 2f;
                for (int oz = rz + 1; oz + s.h < rz + rh; oz++)
                {
                    float dz = oz + hh - origin.z;
                    if (Mathf.Abs(dz) > maxDist) continue;
                    for (int ox = rx + 1; ox + s.w < rx + rw; ox++)
                    {
                        float dx = ox + hw - origin.x;
                        if (dx * dx + dz * dz > maxDist * maxDist) continue;
                        Offer(Evaluate(s, ox, oz, origin, distWeight));
                    }
                }
            }
            return best;
        }

        // Why the shape does not fit at this offset (model-facing, a few cells only).
        public string Explain(Shape s, int ox, int oz)
        {
            var problems = new List<string>();
            var seen = new HashSet<IntVec3>();
            void Add(IntVec3 c, string why) { if (problems.Count < 6 && seen.Add(c)) problems.Add(CellText(c) + " " + why); }
            if (ox < 0 || oz < 0 || ox + s.w > map.Size.x || oz + s.h > map.Size.z) return "the block (" + s.w + "x" + s.h + ") does not fit on the map there";
            for (int i = 0; i < s.outers.Count; i++)
            {
                var outer = new CellRect(s.outers[i].minX + ox, s.outers[i].minZ + oz, s.outers[i].Width, s.outers[i].Height);
                var inner = new CellRect(s.inners[i].minX + ox, s.inners[i].minZ + oz, s.inners[i].Width, s.inners[i].Height);
                foreach (var c in outer)
                {
                    int f = Flags(c);
                    bool inside = inner.Contains(c);
                    if ((f & F_Fog) != 0) Add(c, "is unexplored");
                    else if ((f & F_Edge) != 0) Add(c, "is too close to the map edge");
                    else if ((f & F_Zone) != 0) Add(c, "is part of a zone (stockpile/growing)");
                    else if ((f & F_Thing) != 0) Add(c, "has a building or plan on it");
                    else if ((f & F_Fence) != 0 && !s.penFence) Add(c, "has a fence or fence gate");
                    else if (inside && (f & F_Rock) != 0) Add(c, "is rock (mine it first)");
                    else if (inside && (f & F_Solid) != 0) Add(c, "has a wall/door that would end up inside");
                    else if (inside && (f & F_NoMedium) != 0) Add(c, "is water, marsh, mud or soft ground");
                    else if (!inside && (f & F_Solid) == 0 && (f & F_NoHeavy) != 0) Add(c, "can't carry a wall (water, marsh, mud or soft ground)");
                    else if (!inside && (f & F_Solid) == 0 && (f & F_KeepOpen) != 0) Add(c, "must stay free (in front of a door or workbench)");
                    else if (!inside && (f & F_Door) != 0 && i != s.corridorIndex) Add(c, "is an existing door (it would lead into the room)");
                }
            }
            if (problems.Count == 0) return "no walkable ground in front of the entrance";
            return string.Join("; ", problems);
        }

        // ---------------- origin ("near") ----------------
        // Median position of the colony's buildings (fallback: colonists, camera, map centre).
        public static IntVec3 ColonyCenter(Map map)
        {
            try
            {
                var pts = map.listerBuildings.allBuildingsColonist.Where(b => b != null && b.Spawned).Select(b => b.Position).ToList();
                if (pts.Count < 3) pts = map.mapPawns.FreeColonistsSpawned.Select(p => p.Position).ToList();
                if (pts.Count > 0)
                {
                    var xs = pts.Select(p => p.x).OrderBy(v => v).ToList();
                    var zs = pts.Select(p => p.z).OrderBy(v => v).ToList();
                    var c = new IntVec3(xs[xs.Count / 2], 0, zs[zs.Count / 2]);
                    if (c.InBounds(map)) return c;
                }
            }
            catch (Exception e) { LogOnce("colony center", e); }
            try { var cam = Find.CameraDriver.MapPosition; if (cam.InBounds(map)) return cam; } catch { }
            return map.Center;
        }

        // near: "colony" (default), "camera", "x,z", {x,z}, or a pawn/thing reference. explicitNear: the model named a
        // specific place (the block then stays closer to it).
        public static bool TryResolveNear(JsonValue near, Map map, out IntVec3 origin, out bool explicitNear, out string error)
        {
            origin = IntVec3.Invalid;
            explicitNear = false;
            error = null;
            if (near == null || near.IsNull) { origin = ColonyCenter(map); return true; }
            if (near.IsObject)
            {
                if (!TryReadCell(near, map, out origin, out error)) return false;
                explicitNear = true;
                return true;
            }
            var s = near.AsString()?.Trim();
            if (string.IsNullOrEmpty(s)) { origin = ColonyCenter(map); return true; }
            switch (s.ToLowerInvariant())
            {
                case "colony": case "base": case "home": case "colony_center": case "auto":
                    origin = ColonyCenter(map); return true;
                case "camera": case "view": case "screen": case "here":
                    try { origin = Find.CameraDriver.MapPosition; } catch { }
                    if (!origin.IsValid || !origin.InBounds(map)) origin = map.Center;
                    explicitNear = true;
                    return true;
            }
            var parts = s.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int z))
            {
                origin = new IntVec3(x, 0, z);
                if (!origin.InBounds(map)) { error = "Cell (" + x + ", " + z + ") is outside the map (size " + map.Size.x + " x " + map.Size.z + ")."; return false; }
                explicitNear = true;
                return true;
            }
            var refs = new Refs(map);
            if (!refs.TryThing(near, out var t, out error)) return false;
            if (t.MapHeld != map) { error = Label(t) + " is not on the current map."; return false; }
            origin = t.PositionHeld;
            explicitNear = true;
            return true;
        }

        // ---------------- preview → execute memory ----------------
        // The plan card shows a spot; the same call then has to build exactly there, even though the search would run
        // again. Keyed by tool + arguments + map, valid for a while of real time.
        static string memoKey;
        static Map memoMap;
        static int memoTag, memoX, memoZ;
        static float memoTime = -9999f;

        public static void Remember(string tool, JsonValue args, Map map, Candidate c)
        {
            if (c == null) return;
            memoKey = tool + "|" + (args?.ToJson() ?? "");
            memoMap = map;
            memoTag = c.shape.tag; memoX = c.ox; memoZ = c.oz;
            memoTime = Time.realtimeSinceStartup;
        }

        public static bool Recall(string tool, JsonValue args, Map map, out int tag, out int x, out int z)
        {
            tag = memoTag; x = memoX; z = memoZ;
            if (memoKey == null || memoMap != map || Time.realtimeSinceStartup - memoTime > 1200f) return false;
            return memoKey == tool + "|" + (args?.ToJson() ?? "");
        }
    }
}
