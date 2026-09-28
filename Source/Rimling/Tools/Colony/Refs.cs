using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using Verse;

namespace Rimling.Tools.Colony
{
    // Resolves pawn/thing/workbench references given by the model: the numeric thingIDNumber (preferred,
    // returned by every read tool), a load id ("Thing_Human1234") or a case-insensitive unique name.
    // One instance per tool call (it caches an id index for the current map). MAIN THREAD.
    internal sealed class Refs
    {
        public readonly Map Map;
        Dictionary<int, Thing> index;

        public Refs(Map map) { Map = map; }

        // ---------- ids ----------
        public static bool TryParseId(JsonValue v, out int id, out string loadId)
        {
            id = -1;
            loadId = null;
            if (v == null || v.IsNull) return false;
            if (v.IsNumber) { id = (int)Math.Round(v.Number); return id >= 0; }
            var s = v.AsString()?.Trim();
            if (string.IsNullOrEmpty(s)) return false;
            if (s.StartsWith("#")) s = s.Substring(1).Trim();
            if (s.StartsWith("Thing_", StringComparison.Ordinal)) { loadId = s; return true; }
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out id) && id >= 0;
        }

        void BuildIndex()
        {
            index = new Dictionary<int, Thing>();
            if (Map == null) return;
            var all = Map.listerThings.AllThings;
            for (int i = 0; i < all.Count; i++)
            {
                var t = all[i];
                if (t != null && t.thingIDNumber >= 0 && !index.ContainsKey(t.thingIDNumber)) index[t.thingIDNumber] = t;
            }
            foreach (var p in Map.mapPawns.AllPawns.ToList())
                if (p != null && !index.ContainsKey(p.thingIDNumber)) index[p.thingIDNumber] = p;
        }

        public Thing ThingById(int id)
        {
            if (index == null) BuildIndex();
            return index.TryGetValue(id, out var t) && t != null && !t.Destroyed ? t : null;
        }

        Thing ThingByLoadId(string loadId)
        {
            if (Map == null) return null;
            foreach (var t in Map.listerThings.AllThings) if (t.GetUniqueLoadID() == loadId) return t;
            foreach (var p in Map.mapPawns.AllPawns) if (p.GetUniqueLoadID() == loadId) return p;
            return null;
        }

        static Pawn PawnAnywhere(int id, string loadId)
        {
            foreach (var p in GameCompat.AllMapsCaravansAndTravellingTransporters_Alive)
                if (p != null && (loadId != null ? p.GetUniqueLoadID() == loadId : p.thingIDNumber == id)) return p;
            return null;
        }

        public static string Describe(Thing t)
        {
            if (t == null) return "?";
            var s = ColonyUtil.Label(t) + " (id " + t.thingIDNumber;
            if (t.Spawned) s += ", at " + t.Position.x + "," + t.Position.z;
            return s + ")";
        }

        static string Candidates(IEnumerable<Thing> list, int max = 8)
        {
            var l = list.Take(max + 1).ToList();
            var s = string.Join("; ", l.Take(max).Select(Describe));
            if (l.Count > max) s += "; …";
            return s;
        }

        // ---------- pawns ----------
        static IEnumerable<string> PawnNames(Pawn p)
        {
            yield return p.LabelShort;
            if (p.Name != null)
            {
                yield return p.Name.ToStringShort;
                yield return p.Name.ToStringFull;
                if (p.Name is NameTriple nt)
                {
                    yield return nt.First;
                    yield return nt.Last;
                    yield return nt.Nick;
                }
            }
            else
            {
                if (p.kindDef != null) yield return p.kindDef.label;
                yield return p.def?.label;
            }
        }

        static bool IsOurs(Pawn p) => p.Faction == Faction.OfPlayer || p.IsPrisonerOfColony || p.IsSlaveOfColony;

        public bool TryPawn(JsonValue r, out Pawn pawn, out string error, bool onMapOnly = true)
        {
            pawn = null;
            error = null;
            if (r == null || r.IsNull || string.IsNullOrEmpty(r.AsString())) { error = "A pawn reference (id or name) is required."; return false; }

            if (TryParseId(r, out int id, out string loadId))
            {
                Thing t = loadId != null ? ThingByLoadId(loadId) : ThingById(id);
                pawn = t as Pawn ?? (t as Corpse)?.InnerPawn;
                if (pawn == null && !onMapOnly) pawn = PawnAnywhere(id, loadId);
                if (pawn == null)
                {
                    var elsewhere = PawnAnywhere(id, loadId);
                    error = elsewhere != null
                        ? "Pawn " + Describe(elsewhere) + " is not on the current map."
                        : (t != null ? "Id " + r.AsString() + " is " + Describe(t) + ", not a pawn." : "No pawn with id " + r.AsString() + " on the current map.");
                    return false;
                }
                return true;
            }

            string q = r.AsString().Trim();
            var pools = new List<List<Pawn>>();
            var ours = new List<Pawn>();
            var others = new List<Pawn>();
            if (Map != null)
            {
                foreach (var p in Map.mapPawns.AllPawns.ToList())
                {
                    if (p == null || p.Destroyed) continue;
                    if (IsOurs(p)) ours.Add(p);
                    else if (p.Spawned && !p.Position.Fogged(Map)) others.Add(p);
                }
            }
            pools.Add(ours);
            pools.Add(others);
            if (!onMapOnly)
            {
                var away = new List<Pawn>();
                foreach (var p in GameCompat.AllMapsCaravansAndTravellingTransporters_Alive_OfPlayerFaction)
                    if (p != null && !ours.Contains(p)) away.Add(p);
                pools.Add(away);
            }

            // exact name matches first (pool by pool), then partial matches
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (var pool in pools)
                {
                    var hits = pool.Where(p => PawnNames(p).Any(n => Matches(n, q, pass == 1))).Distinct().ToList();
                    if (hits.Count == 1) { pawn = hits[0]; return true; }
                    if (hits.Count > 1)
                    {
                        error = "Several pawns match '" + q + "': " + Candidates(hits.Cast<Thing>()) + ". Use the id number.";
                        return false;
                    }
                }
            }
            error = "No pawn called '" + q + "' found" + (onMapOnly ? " on the current map" : "") + ". Use get_colonists to see ids.";
            return false;
        }

        static bool Matches(string name, string q, bool partial)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (!partial) return string.Equals(name.Trim(), q, StringComparison.OrdinalIgnoreCase);
            return q.Length >= 2 && name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // Resolves an array (or single value) of pawn refs. "all" = every free colonist on the map.
        public bool TryPawns(JsonValue list, List<Pawn> result, out string error, Func<Pawn, bool> allFilter = null)
        {
            error = null;
            var items = ColonyUtil.Items(list);
            if (items.Count == 0) { error = "At least one pawn is required."; return false; }
            foreach (var it in items)
            {
                var s = it.AsString();
                if (s != null && string.Equals(s.Trim(), "all", StringComparison.OrdinalIgnoreCase))
                {
                    if (Map == null) continue;
                    foreach (var p in Map.mapPawns.FreeColonists)
                        if ((allFilter == null || allFilter(p)) && !result.Contains(p)) result.Add(p);
                    continue;
                }
                if (!TryPawn(it, out var pawn, out error)) return false;
                if (!result.Contains(pawn)) result.Add(pawn);
            }
            if (result.Count == 0) { error = "No matching pawns."; return false; }
            return true;
        }

        // ---------- things ----------
        static IEnumerable<string> ThingNames(Thing t)
        {
            yield return t.LabelNoCount;
            yield return t.LabelShort;
            yield return t.def?.label;
            yield return t.def?.defName;
        }

        public bool TryThing(JsonValue r, out Thing thing, out string error)
        {
            thing = null;
            error = null;
            if (r == null || r.IsNull || string.IsNullOrEmpty(r.AsString())) { error = "A thing reference (id or name) is required."; return false; }
            if (TryParseId(r, out int id, out string loadId))
            {
                thing = loadId != null ? ThingByLoadId(loadId) : ThingById(id);
                if (thing == null) { error = "Nothing with id " + r.AsString() + " on the current map."; return false; }
                return true;
            }
            string q = r.AsString().Trim();
            // a pawn name? (an ambiguous pawn name is reported as such instead of "not found")
            if (TryPawn(r, out var pawn, out var pawnErr)) { thing = pawn; return true; }
            if (pawnErr != null && pawnErr.StartsWith("Several pawns", StringComparison.Ordinal)) { error = pawnErr; return false; }
            if (Map == null) { error = "No map."; return false; }

            var pools = new List<IEnumerable<Thing>>
            {
                Map.listerBuildings.allBuildingsColonist.Cast<Thing>(),
                Map.listerThings.AllThings.Where(t => t.Spawned && !t.Position.Fogged(Map) && !(t is Pawn))
            };
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (var pool in pools)
                {
                    var hits = pool.Where(t => ThingNames(t).Any(n => Matches(n, q, pass == 1))).Distinct().Take(50).ToList();
                    if (hits.Count == 1) { thing = hits[0]; return true; }
                    if (hits.Count > 1)
                    {
                        error = "Several things match '" + q + "': " + Candidates(hits) + ". Use the id number (find_things lists ids).";
                        return false;
                    }
                }
            }
            error = "Nothing called '" + q + "' found on the current map. Use find_things to get ids.";
            return false;
        }

        // ---------- workbenches (anything with a bill stack, except pawns) ----------
        public List<Thing> BillGivers()
        {
            var res = new List<Thing>();
            if (Map == null) return res;
            foreach (var b in Map.listerBuildings.allBuildingsColonist)
                if (b is IBillGiver g && g.BillStack != null && b.Spawned) res.Add(b);
            return res;
        }

        public bool TryBillGiver(JsonValue r, out Thing bench, out string error)
        {
            bench = null;
            error = null;
            if (r == null || r.IsNull || string.IsNullOrEmpty(r.AsString())) { error = "A workbench (id or name) is required."; return false; }
            if (TryParseId(r, out int id, out string loadId))
            {
                var t = loadId != null ? ThingByLoadId(loadId) : ThingById(id);
                if (t is IBillGiver g && !(t is Pawn) && g.BillStack != null) { bench = t; return true; }
                error = t == null ? "Nothing with id " + r.AsString() + " on the current map." : Describe(t) + " is not a workbench (it takes no bills).";
                return false;
            }
            string q = r.AsString().Trim();
            var givers = BillGivers();
            for (int pass = 0; pass < 2; pass++)
            {
                var hits = givers.Where(t => ThingNames(t).Any(n => Matches(n, q, pass == 1))).ToList();
                if (hits.Count == 1) { bench = hits[0]; return true; }
                if (hits.Count > 1)
                {
                    error = "Several workbenches match '" + q + "': " + Candidates(hits) + ". Use the id number.";
                    return false;
                }
            }
            error = "No workbench called '" + q + "'. Workbenches here: " + (givers.Count == 0 ? "none" : Candidates(givers, 12)) + ".";
            return false;
        }

        // ---------- defs ----------
        // Finds a def by defName or label (case-insensitive); unique partial match as fallback.
        public static T FindDef<T>(string q, Func<T, bool> filter, out string error, string what) where T : Def
        {
            error = null;
            if (string.IsNullOrEmpty(q)) { error = what + " is required."; return null; }
            q = q.Trim();
            var all = DefDatabase<T>.AllDefsListForReading;
            T exact = DefDatabase<T>.GetNamedSilentFail(q);
            if (exact != null && (filter == null || filter(exact))) return exact;
            var byName = all.Where(d => (filter == null || filter(d)) &&
                (string.Equals(d.defName, q, StringComparison.OrdinalIgnoreCase) || string.Equals(d.label, q, StringComparison.OrdinalIgnoreCase))).ToList();
            if (byName.Count == 1) return byName[0];
            if (byName.Count > 1)
            {
                error = "Several " + what + " match '" + q + "': " + string.Join(", ", byName.Take(8).Select(d => d.defName)) + ". Use the defName.";
                return null;
            }
            if (q.Length >= 3)
            {
                var partial = all.Where(d => (filter == null || filter(d)) &&
                    ((d.label != null && d.label.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) || d.defName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
                if (partial.Count == 1) return partial[0];
                if (partial.Count > 1)
                {
                    error = "'" + q + "' is ambiguous (" + what + "): " + string.Join(", ", partial.Take(10).Select(d => d.defName + (d.label != null ? " (" + d.label + ")" : ""))) + (partial.Count > 10 ? ", …" : "") + ". Use the exact defName.";
                    return null;
                }
            }
            // Separator-insensitive fallback: models often write Table_Machining for TableMachining or "machining table".
            string norm = Squash(q);
            if (norm.Length >= 3)
            {
                var squashed = all.Where(d => (filter == null || filter(d)) && (Squash(d.defName) == norm || (d.label != null && Squash(d.label) == norm))).ToList();
                if (squashed.Count == 1) return squashed[0];
            }
            error = "Unknown " + what + " '" + q + "'.";
            return null;
        }

        static string Squash(string s)
        {
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s) if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }
    }
}
