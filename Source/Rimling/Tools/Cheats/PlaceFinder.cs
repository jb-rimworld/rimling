using RimWorld;
using Verse;

namespace Rimling.Tools.Cheats
{
    // Solves the "spawn needs a clicked target cell" problem: drop pods (no click) by default,
    // last player-built building, or colony centroid.
    // Ported from Majestas (Source/Majestas/Tools/PlaceFinder.cs), namespace only change.
    public static class PlaceFinder
    {
        public static IntVec3 LastPlayerBuiltCell = IntVec3.Invalid;

        public static IntVec3 DropSpot(Map map)
        {
            try { return DropCellFinder.TradeDropSpot(map); } catch { }
            try { return DropCellFinder.RandomDropSpot(map); } catch { }
            return map.Center;
        }

        public static IntVec3 ColonyCenter(Map map)
        {
            try
            {
                var pawns = map.mapPawns.FreeColonistsSpawned;
                if (pawns.Count > 0)
                {
                    int x = 0, z = 0;
                    foreach (var p in pawns) { x += p.Position.x; z += p.Position.z; }
                    return new IntVec3(x / pawns.Count, 0, z / pawns.Count);
                }
            }
            catch { }
            return map.Center;
        }

        public static IntVec3 GroundSpot(Map map)
        {
            if (LastPlayerBuiltCell.IsValid && LastPlayerBuiltCell.InBounds(map))
            {
                IntVec3 near;
                if (CellFinder.TryFindRandomCellNear(LastPlayerBuiltCell, map, 6,
                        c => c.Standable(map) && !c.Fogged(map), out near))
                    return near;
            }
            var center = ColonyCenter(map);
            IntVec3 res;
            if (CellFinder.TryFindRandomCellNear(center, map, 12, c => c.Standable(map) && !c.Fogged(map), out res))
                return res;
            return center;
        }
    }
}
