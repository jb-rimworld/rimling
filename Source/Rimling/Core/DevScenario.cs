using System;
using System.Linq;
using RimWorld;
using Verse;

namespace Rimling.Core
{
    // Dev-only helpers for building test scenarios (dev channel commands /instantbuild, /sowzones, /skipdays). MAIN THREAD.
    internal static class DevScenario
    {
        // Every player blueprint and frame on the current map becomes the finished building / floor, like god mode.
        public static string InstantBuild()
        {
            var map = Find.CurrentMap;
            if (map == null) return "no map";
            int built = 0, floors = 0, failed = 0;
            var list = map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint).Concat(map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame))
                .Where(t => t.Faction == Faction.OfPlayer).ToList();
            // floors first, then buildings
            foreach (var t in list.OrderBy(t => t.def.entityDefToBuild is TerrainDef ? 0 : 1))
            {
                try
                {
                    if (t.Destroyed) continue;
                    var target = t.def.entityDefToBuild;
                    var pos = t.Position; var rot = t.Rotation; var stuff = t.Stuff;
                    if (t is Frame f && f.resourceContainer != null) f.resourceContainer.ClearAndDestroyContents();
                    t.Destroy(DestroyMode.Vanish);
                    if (target is TerrainDef td) { map.terrainGrid.SetTerrain(pos, td); floors++; continue; }
                    if (!(target is ThingDef thd)) { failed++; continue; }
                    var thing = ThingMaker.MakeThing(thd, thd.MadeFromStuff ? (stuff ?? GenStuff.DefaultStuffFor(thd)) : null);
                    thing.SetFactionDirect(Faction.OfPlayer);
                    var q = thing.TryGetComp<CompQuality>();
                    q?.SetQuality(QualityCategory.Normal, ArtGenerationContext.Colony);
                    GenSpawn.Spawn(thing, pos, map, rot, WipeMode.VanishOrMoveAside);
                    built++;
                }
                catch (Exception e) { failed++; RLog.Debug("instantbuild: " + e.Message); }
            }
            return "instantbuild: " + built + " buildings, " + floors + " floors, " + failed + " failed";
        }

        // Every growing zone gets its plant at the given growth (0..1).
        public static string SowZones(float growth)
        {
            var map = Find.CurrentMap;
            if (map == null) return "no map";
            int n = 0;
            foreach (var z in map.zoneManager.AllZones.OfType<Zone_Growing>())
            {
                var plantDef = z.GetPlantDefToGrow();
                if (plantDef == null) continue;
                foreach (var c in z.Cells)
                {
                    var existing = c.GetPlant(map);
                    if (existing != null)
                    {
                        if (existing.def == plantDef) continue;
                        existing.Destroy(DestroyMode.Vanish);   // wild grass, bushes, trees: a field is cleared before sowing
                    }
                    if (!plantDef.CanEverPlantAt(c, map)) continue;
                    var plant = (Plant)ThingMaker.MakeThing(plantDef);
                    plant.Growth = Math.Max(0.05f, Math.Min(1f, growth));
                    GenSpawn.Spawn(plant, c, map);
                    n++;
                }
            }
            return "sowzones: " + n + " plants at " + growth;
        }

        public static string SkipDays(float days)
        {
            var tm = Find.TickManager;
            if (tm == null) return "no game";
            int add = (int)(days * 60000f);
            tm.DebugSetTicksGame(tm.TicksGame + add);
            return "skipdays: now tick " + tm.TicksGame + " (day " + (tm.TicksGame / 60000) + ")";
        }
    
        // Enclosed player rooms: roof, remove plants/chunks/filth, optional floor (TerrainDef defName).
        public static string FinishRooms(string floor)
        {
            var map = Find.CurrentMap;
            if (map == null) return "no map";
            TerrainDef td = string.IsNullOrEmpty(floor) ? null : DefDatabase<TerrainDef>.GetNamedSilentFail(floor);
            int rooms = 0, cells = 0, removed = 0;
            var seen = new System.Collections.Generic.HashSet<Room>();
            foreach (var b in map.listerBuildings.allBuildingsColonist.ToList())
            {
                foreach (var c in GenAdj.CellsAdjacent8Way(b))
                {
                    if (!c.InBounds(map)) continue;
                    var room = c.GetRoom(map);
                    if (room == null || room.PsychologicallyOutdoors || room.TouchesMapEdge || room.CellCount > 400 || !seen.Add(room)) continue;
                    rooms++;
                    foreach (var rc in room.Cells)
                    {
                        map.roofGrid.SetRoof(rc, RoofDefOf.RoofConstructed);
                        foreach (var t in rc.GetThingList(map).ToList())
                            if (t is Plant || t.def.thingCategories != null && t.def.thingCategories.Contains(ThingCategoryDefOf.StoneChunks) || t is Filth) { t.Destroy(DestroyMode.Vanish); removed++; }
                        if (td != null) map.terrainGrid.SetTerrain(rc, td);
                        cells++;
                    }
                }
            }
            return "finishrooms: " + rooms + " rooms, " + cells + " cells roofed" + (td != null ? " and floored" : "") + ", " + removed + " things removed";
        }

        // A power conduit under every player wall (walls do not carry power in RimWorld; conduits may sit under them).
        public static string ConduitWalls()
        {
            var map = Find.CurrentMap;
            if (map == null) return "no map";
            var conduit = DefDatabase<ThingDef>.GetNamedSilentFail("PowerConduit");
            if (conduit == null) return "no PowerConduit def";
            int n = 0;
            foreach (var b in map.listerBuildings.allBuildingsColonist.ToList())
            {
                if (b.def.building == null || !b.def.building.isPlaceOverableWall && b.def != ThingDefOf.Wall) continue;
                if (b.Position.GetThingList(map).Any(t => t.def == conduit)) continue;
                var c = ThingMaker.MakeThing(conduit);
                c.SetFactionDirect(Faction.OfPlayer);
                GenSpawn.Spawn(c, b.Position, map, WipeMode.FullRefund);
                n++;
            }
            return "conduitwalls: " + n + " conduits";
        }
    }
}
