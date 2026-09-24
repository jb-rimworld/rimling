using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // Places construction blueprints exactly the way a player's click with an Architect build tool does
    // (Designator_Build.DesignateSingleCell, non-god-mode path), plus validation helpers used by
    // place_blueprints and build_room. MAIN THREAD.
    internal static class BlueprintPlacer
    {
        public sealed class Item
        {
            public BuildableDef def;
            public ThingDef stuff;
            public IntVec3 cell;
            public Rot4 rot = Rot4.North;
            public int wipes;          // existing blueprints/things this will replace
            public bool reuse;         // build_room: an existing wall/door is kept, nothing placed
            public CellRect Rect => GenAdj.OccupiedRect(cell, rot, def.Size);
        }

        public static BuildableDef FindBuildable(string q, out string error)
        {
            var d = Refs.FindDef<ThingDef>(q, t => t.BuildableByPlayer && t.blueprintDef != null, out error, "buildable thing");
            if (d != null) return d;
            string thingErr = error;
            var terr = Refs.FindDef<TerrainDef>(q, t => t.BuildableByPlayer && t.blueprintDef != null, out var terrErr, "floor");
            if (terr != null) { error = null; return terr; }
            error = thingErr != null && thingErr.StartsWith("Unknown") ? thingErr + " (not a known building or floor)" : thingErr ?? terrErr;
            return null;
        }

        // Research / ideoligion / prerequisites: can the player build this right now?
        public static bool CanPlayerBuild(BuildableDef def, out string why)
        {
            why = null;
            Designator_Build des = null;
            try { des = BuildCopyCommandUtility.FindAllowedDesignator(def); } catch (Exception e) { LogOnce("find designator", e); }
            if (des != null) return true;
            var missing = new List<string>();
            try
            {
                if (def.researchPrerequisites != null) missing.AddRange(def.researchPrerequisites.Where(r => r != null && !r.IsFinished).Select(r => r.defName));
            }
            catch { }
            why = Label(def) + " can't be built yet" + (missing.Count > 0 ? " (needs research: " + string.Join(", ", missing) + ")" : " (locked by research, ideoligion or a missing prerequisite building)") + ".";
            return false;
        }

        public static ThingDef FindStuff(string q, out string error)
            => Refs.FindDef<ThingDef>(q, t => t.IsStuff, out error, "material");

        // Explicit stuff must be allowed for the def; otherwise pick the allowed material the colony has most of.
        public static ThingDef PickStuff(BuildableDef def, Map map, ThingDef requested, out string error)
        {
            error = null;
            if (!def.MadeFromStuff) return null;
            var allowed = GenStuff.AllowedStuffsFor(def).ToList();
            if (requested != null)
            {
                if (!allowed.Contains(requested))
                {
                    error = Label(def) + " can't be made of " + Label(requested) + ". Allowed: " + string.Join(", ", allowed.Take(12).Select(s => s.defName)) + ".";
                    return null;
                }
                return requested;
            }
            // never pick currency or precious materials on our own (walls of silver or gold would be a nasty surprise)
            var sensible = allowed.Where(s => s != ThingDefOf.Silver && s.BaseMarketValue < 4f).ToList();
            if (sensible.Count > 0) allowed = sensible;
            ThingDef best = null;
            int bestCount = 0;
            foreach (var s in allowed)
            {
                int n = 0;
                try { n = map.resourceCounter.GetCount(s); } catch { }
                if (n > bestCount) { best = s; bestCount = n; }
            }
            var fallback = GenStuff.DefaultStuffFor(def);
            return best ?? (fallback != null && allowed.Contains(fallback) ? fallback : allowed.FirstOrDefault()) ?? fallback;
        }

        public static AcceptanceReport Check(Item it, Map map)
        {
            try { return GenConstruct.CanPlaceBlueprintAt(it.def, it.cell, it.rot, map, false, null, null, it.stuff); }
            catch (Exception e) { LogOnce("CanPlaceBlueprintAt", e); return "error: " + e.Message; }
        }

        public static bool IsInstant(BuildableDef def, ThingDef stuff)
        {
            try { return def.GetStatValueAbstract(StatDefOf.WorkToBuild, stuff) <= 0f; } catch { return false; }
        }

        // How many existing things the blueprint would replace (other blueprints, replaceable frames...).
        public static int CountWipes(Item it, Map map)
        {
            int n = 0;
            try
            {
                foreach (var c in it.Rect)
                {
                    if (!c.InBounds(map)) continue;
                    foreach (var t in map.thingGrid.ThingsListAt(c))
                    {
                        if (t is Frame f && it.def.blueprintDef.replaceTags.NotNullAndContainsAnyElement(f.def.replaceTags)) n++;
                        else if (GenSpawn.SpawningWipes(it.def.blueprintDef, t.def)) n++;
                    }
                }
            }
            catch (Exception e) { LogOnce("count wipes", e); }
            return n;
        }

        // Mirrors Designator_Build.DesignateSingleCell (without god mode / instant build).
        public static Thing Place(Item it, Map map)
        {
            var c = it.cell;
            var thingList = c.GetThingList(map);
            for (int i = thingList.Count - 1; i >= 0; i--)
                if (thingList[i] is Frame frame && it.def.blueprintDef.replaceTags.NotNullAndContainsAnyElement(frame.def.replaceTags))
                    frame.Destroy(DestroyMode.Cancel);
            GenSpawn.WipeExistingThings(c, it.rot, it.def.blueprintDef, map, DestroyMode.Deconstruct);
            var bp = GenConstruct.PlaceBlueprintForBuild(it.def, c, map, it.rot, Faction.OfPlayer, it.stuff);
            try { FleckMaker.ThrowMetaPuffs(GenAdj.OccupiedRect(c, it.rot, it.def.Size), map); } catch { }
            if (it.def.PlaceWorkers != null)
            {
                for (int i = 0; i < it.def.PlaceWorkers.Count; i++)
                {
                    try { it.def.PlaceWorkers[i].PostPlace(map, it.def, c, it.rot); }
                    catch (Exception e) { LogOnce("PostPlace " + it.def.defName, e); }
                }
            }
            return bp;
        }

        // What we placed. Blueprints are replaced by Frames once construction starts, so undo looks them up by cell + def.
        public sealed class Placed { public BuildableDef def; public IntVec3 cell; public Map map; }

        public static Placed Record(Item it, Map map) => new Placed { def = it.def, cell = it.cell, map = map };

        // Undo/rollback: cancels what is still a blueprint or an unfinished frame (frames refund their materials like the Cancel tool).
        // Finished buildings are left alone.
        public static int Remove(IEnumerable<Placed> placed)
        {
            int n = 0;
            foreach (var p in placed.ToList())
            {
                if (p?.map == null || !Find.Maps.Contains(p.map) || !p.cell.InBounds(p.map)) continue;
                foreach (var t in p.cell.GetThingList(p.map).ToList())
                {
                    if (t == null || t.Destroyed || t.Faction != Faction.OfPlayer || t.Position != p.cell) continue;
                    if ((t is Blueprint_Build || t is Frame) && t.def.entityDefToBuild == p.def) { t.Destroy(DestroyMode.Cancel); n++; }
                }
            }
            return n;
        }

        // Cost check against stockpiled resources; returns human-readable shortages (English for the model, translated for the player).
        public static void Shortages(IEnumerable<Item> items, Map map, List<string> modelLines, List<string> playerLines)
        {
            var need = new Dictionary<ThingDef, int>();
            foreach (var it in items)
            {
                if (it.reuse) continue;
                List<ThingDefCountClass> cost = null;
                try { cost = it.def.CostListAdjusted(it.stuff, false); } catch { }
                if (cost == null) continue;
                foreach (var c in cost)
                    if (c?.thingDef != null) need[c.thingDef] = (need.TryGetValue(c.thingDef, out int v) ? v : 0) + c.count;
            }
            foreach (var kv in need)
            {
                int have = 0;
                try { have = map.resourceCounter.GetCount(kv.Key); } catch { }
                if (have >= kv.Value) continue;
                modelLines?.Add("not enough " + kv.Key.label + " (need " + kv.Value + ", have " + have + ")");
                playerLines?.Add(Tx("Shortage", Label(kv.Key), kv.Value, have));
            }
        }
    }
}
