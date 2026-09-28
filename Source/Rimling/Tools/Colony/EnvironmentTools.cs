using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Rimling.Core;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // get_environment: map type, date/season and the outdoor growing period, mod-aware crop and storage advice, and
    // safety warnings (trapped pawns/animals, beds, temperature danger, active game conditions). Read-only.
    // The brief path runs every autopilot turn on the main thread: it is cached and never throws.
    [RimlingToolProvider]
    public static class EnvironmentTools
    {
        // Plants only grow while not resting (day 25 %..80 %), so real days at 100 % growth rate = growDays / 0.55.
        const float ActiveDayFraction = 0.55f;
        const float FitMargin = 1.15f;

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "get_environment",
                Category = ReadCategory,
                Description =
                    "Environment, season and safety check for a colony map (current map by default). Returns: map type (biome, hills, " +
                    "coast/river/caves, size, space/pocket map, yearly temperature range); date, season and the outdoor growing period " +
                    "with days left until growing stops (or starts); every crop the colony can plant now (mods included) with real grow " +
                    "days, yield, whether it still fits this season, sorted best food first; buildable storage (mods included) and existing " +
                    "stockpiles/shelves/freezer; and warnings: pawns or animals TRAPPED (cannot reach the colony or map edge, e.g. walled in), " +
                    "blueprints that would enclose a pawn once built, colonists without a (roofed) bed, heat/cold danger, active game " +
                    "conditions (toxic fallout, cold snap...). brief=true gives at most 4 lines. " +
                    "Use it at the start of a game, when planning farming or winter, and whenever you build walls around animals or pawns.",
                ParametersSchema = Schema.Object()
                    .Prop("brief", Schema.Boolean("At most 4 short lines (map, season, growing days left, best crops, trapped pawns, missing stockpile/freezer). Default false."))
                    .Prop("map", Schema.String("Optional: which map - index (0, 1, ...) or part of the settlement/site name. Default: the map currently shown."))
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => Run(a)
            });
        }

        // ============================ entry ============================
        static ToolResult Run(JsonValue a)
        {
            bool brief = false;
            try { brief = a != null && a.GetBool("brief", false); } catch { }
            Map map;
            try
            {
                if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
                    return ToolResult.Fail("unavailable", "No colony is loaded right now.");
                string q = null;
                try { q = Str(a?["map"]); } catch { }
                map = ResolveMap(q, out string err);
                if (map == null) return ToolResult.Fail(string.IsNullOrEmpty(q) ? "unavailable" : "not_found", err);
            }
            catch (Exception e) { LogOnce("env map", e); return ToolResult.Fail("failed", "Could not read the map: " + e.Message); }

            if (brief)
            {
                try { return ToolResult.Success(Brief(map)); }
                catch (Exception e) { LogOnce("env brief", e); return ToolResult.Success("(environment summary unavailable)"); }
            }
            try { return ToolResult.Success(Full(map)); }
            catch (Exception e) { LogOnce("env full", e); return ToolResult.Fail("failed", "get_environment failed: " + e.Message); }
        }

        static Map ResolveMap(string q, out string error)
        {
            error = null;
            var maps = Find.Maps;
            if (string.IsNullOrEmpty(q) || q.Equals("current", StringComparison.OrdinalIgnoreCase))
            {
                var m = MapContext.Current;
                if (m == null) error = "No map is open (the player may be on the world map). Give map = an index or name.";
                return m;
            }
            if (int.TryParse(q, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
            {
                if (idx >= 0 && idx < maps.Count) return maps[idx];
                error = "No map with index " + idx + " (there are " + maps.Count + ").";
                return null;
            }
            foreach (var m in maps)
            {
                string name = MapName(m);
                if (name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return m;
            }
            error = "No map called '" + q + "'. Maps: " + string.Join(", ", maps.Select((m, i) => i + " = " + MapName(m))) + ".";
            return null;
        }

        static string MapName(Map m)
        {
            try { return Strip(m.Parent?.LabelCap ?? ("map " + m.Index)); } catch { return "map"; }
        }

        // ============================ caching ============================
        sealed class Snapshot
        {
            public Map Map;   // the cache belongs to this map object (another save can reuse the same map id and hour)
            public int MapId, Hour;
            public string MapLine, TimeLine, GrowLine, BestCrops;
            public SeasonInfo S;
            public List<CropInfo> Crops;
            public string StorageHint;   // "" = fine
        }

        static Snapshot snap;
        static int trapTick = -99999, trapMap = -1;
        static Map trapMapRef;
        static List<string> trapLines = new List<string>();

        static Snapshot Get(Map map)
        {
            int hour = Find.TickManager.TicksGame / 2500;
            if (snap != null && snap.MapId == map.uniqueID && snap.Hour == hour && ReferenceEquals(snap.Map, map)) return snap;
            var s = new Snapshot { MapId = map.uniqueID, Hour = hour, Map = map };
            s.MapLine = Safe(() => MapLine(map), "map type unknown");
            s.S = Safe(() => ComputeSeason(map), new SeasonInfo());
            s.TimeLine = Safe(() => TimeLine(map), "date unknown");
            s.GrowLine = Safe(() => GrowLine(s.S), "growing period unknown");
            s.Crops = Safe(() => Crops(map, s.S), new List<CropInfo>());
            s.BestCrops = Safe(() => BestCrops(s.Crops), "");
            s.StorageHint = Safe(() => StorageHint(map, s.S), "");
            snap = s;
            return s;
        }

        static T Safe<T>(Func<T> f, T fallback)
        {
            try { return f(); } catch (Exception e) { LogOnce("env part", e); return fallback; }
        }

        static List<string> Trapped(Map map)
        {
            int now = Find.TickManager.TicksGame;
            if (trapMap == map.uniqueID && ReferenceEquals(trapMapRef, map) && now - trapTick < 250 && now >= trapTick) return trapLines;
            var res = new List<string>();
            try { TrappedPawns(map, res); } catch (Exception e) { LogOnce("env trapped", e); }
            try { EnclosedByBlueprints(map, res); } catch (Exception e) { LogOnce("env enclose", e); }
            trapLines = res; trapTick = now; trapMap = map.uniqueID; trapMapRef = map;
            return res;
        }

        // ============================ brief ============================
        static string Brief(Map map)
        {
            var s = Get(map);
            var sb = new StringBuilder();
            sb.Append(s.MapLine).Append(" | ").Append(s.TimeLine).AppendLine();
            sb.Append(s.GrowLine);
            if (!string.IsNullOrEmpty(s.BestCrops)) sb.Append(" | best food crops: ").Append(s.BestCrops);
            sb.AppendLine();
            var trapped = Trapped(map);
            if (trapped.Count > 0)
            {
                sb.Append("TRAPPED: ").Append(string.Join("; ", trapped.Take(3)));
                if (trapped.Count > 3) sb.Append("; +" + (trapped.Count - 3) + " more (get_environment)");
                sb.AppendLine();
            }
            var warn = new List<string>();
            if (!string.IsNullOrEmpty(s.StorageHint)) warn.Add(s.StorageHint);
            string cond = Safe(() => ConditionsShort(map), "");
            if (!string.IsNullOrEmpty(cond)) warn.Add(cond);
            if (warn.Count > 0) sb.Append(string.Join(" | ", warn));
            return sb.ToString().TrimEnd();
        }

        // ============================ full ============================
        static string Full(Map map)
        {
            var s = Get(map);
            var sb = new StringBuilder();
            sb.AppendLine("MAP: " + s.MapLine);
            string climate = Safe(() => ClimateLine(map), null);
            if (!string.IsNullOrEmpty(climate)) sb.AppendLine("  " + climate);
            sb.AppendLine("TIME: " + s.TimeLine);
            sb.AppendLine("GROWING: " + s.GrowLine);

            sb.AppendLine("CROPS (real days at 100% growth; slower when too cold/hot, on poor soil or in low light):");
            int shown = 0;
            foreach (var c in s.Crops)
            {
                if (shown >= 25) { sb.AppendLine("  … " + (s.Crops.Count - shown) + " more (list_defs / get_def_info)"); break; }
                sb.AppendLine("  " + c.Line);
                shown++;
            }
            if (s.Crops.Count == 0) sb.AppendLine("  (none plantable yet)");
            sb.AppendLine("  Tips: short season -> fast crops (rice); potatoes tolerate poor soil; corn is slow but stores long; haygrass/feed for animals; " +
                          "healroot for medicine; before winter stock stored crops, build a freezer and consider indoor hydroponics/sun lamp.");

            sb.AppendLine("STORAGE:");
            foreach (var line in Safe(() => StorageLines(map), new List<string>())) sb.AppendLine("  " + line);
            if (!string.IsNullOrEmpty(s.StorageHint)) sb.AppendLine("  ! " + s.StorageHint);

            sb.AppendLine("SAFETY:");
            var warn = new List<string>();
            foreach (var t in Trapped(map)) warn.Add("TRAPPED: " + t);
            warn.AddRange(Safe(() => BedWarnings(map), new List<string>()));
            warn.AddRange(Safe(() => TemperatureWarnings(map), new List<string>()));
            if (warn.Count == 0) sb.AppendLine("  no problems found");
            foreach (var w in warn.Take(20)) sb.AppendLine("  " + w);
            if (warn.Count > 20) sb.AppendLine("  … " + (warn.Count - 20) + " more");
            string cond = Safe(() => ConditionsLong(map), "");
            sb.AppendLine("CONDITIONS: " + (string.IsNullOrEmpty(cond) ? "none" : cond));
            return sb.ToString().TrimEnd();
        }

        // ============================ map type ============================
        static bool TileValid(Map map)
        {
#if RW16
            return map.Tile.Valid;
#else
            return map.Tile >= 0;
#endif
        }

        static bool IsPocket(Map map)
        {
#if RW15_OR_NEWER
            try { return map.IsPocketMap; } catch { return false; }
#else
            return false;
#endif
        }

        static bool IsSpace(Map map)
        {
#if RW16
            try
            {
                if (map.Biome != null && map.Biome.inVacuum) return true;
                if (map.Tile.Valid && map.Tile.LayerDef != null && map.Tile.LayerDef.isSpace) return true;
            }
            catch { }
#endif
            return false;
        }

        static string MapLine(Map map)
        {
            var parts = new List<string>();
            string biome = map.Biome != null ? Label(map.Biome).ToLowerInvariant() : "unknown biome";
            parts.Add(MapName(map) + ": " + biome);
            if (IsSpace(map)) parts.Add("SPACE/orbit map (vacuum: no outdoor farming, needs oxygen/sealed rooms)");
            if (IsPocket(map)) parts.Add("pocket map (no world tile)");
            if (TileValid(map) && !IsPocket(map))
            {
                var t = Find.WorldGrid[map.Tile];
                if (t != null)
                {
                    parts.Add(HillLabel(t.hilliness));
                    try { if (Find.World.CoastDirectionAt(map.Tile) != Rot4.Invalid) parts.Add("coastal"); } catch { }
                    try
                    {
#if RW16
                        var rivers = (t as SurfaceTile)?.Rivers;
#else
                        var rivers = t.Rivers;
#endif
                        if (rivers != null && rivers.Count > 0 && rivers[0].river != null) parts.Add(Strip(rivers[0].river.label));
                    }
                    catch { }
                    try { if (Find.World.HasCaves(map.Tile)) parts.Add("caves"); } catch { }
#if RW16
                    try
                    {
                        var muts = t.Mutators;
                        if (muts != null && muts.Count > 0) parts.Add("features: " + string.Join(", ", muts.Where(m => m != null).Take(5).Select(m => Strip(m.label ?? m.defName))));
                    }
                    catch { }
#endif
                }
            }
            parts.Add(map.Size.x + "x" + map.Size.z);
            return string.Join(", ", parts);
        }

        static string HillLabel(Hilliness h)
        {
            switch (h)
            {
                case Hilliness.Flat: return "flat";
                case Hilliness.SmallHills: return "small hills";
                case Hilliness.LargeHills: return "large hills";
                case Hilliness.Mountainous: return "mountainous";
                case Hilliness.Impassable: return "impassable mountains";
                default: return h.ToString().ToLowerInvariant();
            }
        }

        static string ClimateLine(Map map)
        {
            if (!TileValid(map) || IsPocket(map)) return null;
            var t = Find.WorldGrid[map.Tile];
            if (t == null) return null;
            float min = GenTemperature.MinTemperatureAtTile(map.Tile), max = GenTemperature.MaxTemperatureAtTile(map.Tile);
            return "climate: yearly avg " + Temp(t.temperature) + " (" + Temp(min) + " to " + Temp(max) + " seasonal), rainfall " +
                   Mathf.RoundToInt(t.rainfall) + " mm, elevation " + Mathf.RoundToInt(t.elevation) + " m";
        }

        static string Temp(float c) => Mathf.RoundToInt(c) + "C";

        // ============================ time / season ============================
        sealed class SeasonInfo
        {
            public bool Known;
            public bool YearRound, Never, Now;
            public float DaysLeft;        // Now: days until outdoor growing stops
            public float DaysUntil;       // !Now: days until it starts
            public float NextPeriodDays;  // !Now: length of the next period
            public int PeriodTwelfths;
            public float OutdoorTemp;
            public bool TempOkNow;        // outdoor temperature is inside the usual 0..58 C growth range right now
            public float MaxYearTemp = 99f;
            public int FrostInDays;       // Now: days until the seasonal temperature drops to 0 C (plants stop)
        }

        static SeasonInfo ComputeSeason(Map map)
        {
            var s = new SeasonInfo();
            try { s.OutdoorTemp = map.mapTemperature.OutdoorTemp; } catch { }
            s.TempOkNow = s.OutdoorTemp > 0f && s.OutdoorTemp < 58f;
            if (IsSpace(map)) { s.Known = true; s.Never = true; return s; }
            if (IsPocket(map) || !TileValid(map))
            {
                s.Known = true;
                bool ok = s.OutdoorTemp >= 6f && s.OutdoorTemp <= 42f;
                s.YearRound = ok; s.Never = !ok; s.Now = ok;
                return s;
            }
            // Step through the coming 60 days with the tile's seasonal temperature (no daily swing), like plants feel it:
            // growth factor 0 at <= 0 C, rising to 1 at 6 C, full up to 42 C, 0 again at 58 C (vanilla plant rules).
            // "Effective" days = days weighted by that factor, so a cold spring counts less than a warm summer.
            long abs = GenTicks.TicksAbs;
            var f = new float[61];
            for (int d = 0; d <= 60; d++)
            {
                float t = GenTemperature.GetTemperatureFromSeasonAtTile((int)(abs + d * 60000L), map.Tile);
                f[d] = t < 6f ? Mathf.Clamp01(t / 6f) : t > 42f ? Mathf.Clamp01((58f - t) / 16f) : 1f;
            }
            try { s.MaxYearTemp = GenTemperature.MaxTemperatureAtTile(map.Tile); } catch { }
            s.Known = true;
            int growing = 0;
            for (int d = 0; d < 60; d++) if (f[d] > 0.05f) growing++;
            s.PeriodTwelfths = growing / 5;
            if (growing >= 60) { s.YearRound = true; s.Now = true; s.DaysLeft = 60f; return s; }
            if (growing == 0) { s.Never = true; return s; }
            if (f[0] > 0.05f)
            {
                s.Now = true;
                float eff = 0f; int k = 0;
                while (k < 60 && f[k] > 0.05f) { eff += f[k]; k++; }
                s.DaysLeft = eff;          // effective growing days left
                s.FrostInDays = k;
            }
            else
            {
                int k = 1;
                while (k < 60 && f[k] <= 0.05f) k++;
                s.DaysUntil = k;
                float eff = 0f; int n = 0;
                while (k + n <= 60 && f[k + n] > 0.05f) { eff += f[k + n]; n++; }
                s.NextPeriodDays = eff;
            }
            return s;
        }

        static string TimeLine(Map map)
        {
            long abs = GenTicks.TicksAbs;
            Vector2 ll = TileValid(map) ? Find.WorldGrid.LongLatOf(map.Tile) : Vector2.zero;
            string date = GenDate.DateFullStringWithHourAt(abs, ll);
            string season = "";
            try { season = GenLocalDate.Season(map).Label(); } catch { }
            int tw = (int)GenLocalDate.Twelfth(map) + 1;
            string temp = "";
            try { temp = ", outdoor " + Temp(map.mapTemperature.OutdoorTemp); } catch { }
            return Strip(date) + (season.Length > 0 ? ", " + season : "") + ", twelfth " + tw + "/12" + temp;
        }

        static string GrowLine(SeasonInfo s)
        {
            if (!s.Known) return "unknown";
            string now = s.TempOkNow ? "" : " (right now it is " + Temp(s.OutdoorTemp) + ": outdoor plants are NOT growing)";
            if (s.Never) return "never outdoors (needs indoor growing: hydroponics or heated greenhouse with sun lamp)" + now;
            if (s.YearRound) return "year-round" + now;
            if (s.Now) return "growing season now: about " + F1(s.DaysLeft) + " effective growing days left, frost/winter (plants stop) in ~" + s.FrostInDays + " days" + now;
            return "not growing season; it starts in ~" + F1(s.DaysUntil) + " days and gives about " + F1(s.NextPeriodDays) + " effective growing days" + now;
        }

        // ============================ crops ============================
        sealed class CropInfo
        {
            public ThingDef Def;
            public string Tag;
            public float RealDays;
            public float NutritionPerDay;
            public bool Fits;
            public string Line;
        }

        static bool CanSowNow(ThingDef d)
        {
            var p = d.plant;
            if (p == null || !p.Sowable) return false;
            if (p.sowTags == null || !p.sowTags.Contains("Ground")) return false;
            if (p.sowResearchPrerequisites != null)
                foreach (var r in p.sowResearchPrerequisites) if (r != null && !r.IsFinished) return false;
            return true;
        }

        static string CropTag(ThingDef d)
        {
            var p = d.plant;
            var h = p.harvestedThingDef;
            try { if (p.IsTree) return "wood"; } catch { }
            if (p.purpose == PlantPurpose.Health) return "medicine";
            if (h != null)
            {
                try { if (h.IsDrug) return "drug"; } catch { }
                if (h.ingestible != null && h.IsNutritionGivingIngestible)
                    return h.ingestible.HumanEdible ? "food" : "feed";
                try { if (h.IsMedicine) return "medicine"; } catch { }
                try
                {
                    if (h.stuffProps?.categories != null && h.stuffProps.categories.Any(c => c != null && c.defName == "Fabric")) return "textile";
                }
                catch { }
            }
            if (p.purpose == PlantPurpose.Beauty) return "beauty";
            if (p.purpose == PlantPurpose.Food) return "food";
            return "misc";
        }

        static List<CropInfo> Crops(Map map, SeasonInfo s)
        {
            var res = new List<CropInfo>();
            float yieldFactor = 1f;
            try { yieldFactor = Find.Storyteller.difficulty.cropYieldFactor; } catch { }
            float window = s.YearRound ? 9999f : s.Now ? s.DaysLeft : s.Never ? 0f : s.NextPeriodDays;
            foreach (var d in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                try
                {
                    if (d?.plant == null || !CanSowNow(d)) continue;
                    var p = d.plant;
                    string tag = CropTag(d);
                    if (tag == "beauty") continue;
                    var c = new CropInfo { Def = d, Tag = tag, RealDays = p.growDays / ActiveDayFraction };
                    var h = p.harvestedThingDef;
                    float yield = p.harvestYield * (p.harvestYieldAffectedByDifficulty ? yieldFactor : 1f);
                    float nut = 0f;
                    if (h != null && h.IsNutritionGivingIngestible)
                        try { nut = h.GetStatValueAbstract(StatDefOf.Nutrition); } catch { }
                    c.NutritionPerDay = c.RealDays > 0f ? nut * yield / c.RealDays : 0f;
                    c.Fits = !s.Never && window >= c.RealDays * FitMargin;
                    var sb = new StringBuilder();
                    sb.Append(Strip(Label(d)).ToLowerInvariant()).Append(" [").Append(tag).Append("] ").Append(F1(c.RealDays)).Append("d");
                    if (h != null && yield > 0f) sb.Append(", ").Append(Mathf.CeilToInt(yield)).Append(' ').Append(Strip(h.label));
                    if (c.NutritionPerDay > 0f) sb.Append(" (").Append(c.NutritionPerDay.ToString("0.000", CultureInfo.InvariantCulture)).Append(" nutr/day/cell)");
                    if (p.sowMinSkill > 0) sb.Append(", skill ").Append(p.sowMinSkill);
                    if (!p.dieIfNoSunlight) sb.Append(", grows in darkness");
                    if (s.Never) sb.Append(" - indoors only");
                    else if (s.YearRound) { }
                    else if (c.Fits) sb.Append(s.Now ? " - fits" : " - fits next season");
                    else sb.Append(s.Now ? " - too slow for " + F1(s.DaysLeft) + " days left (indoors)" : " - too slow for the season (indoors)");
                    if (d.modContentPack != null && !d.modContentPack.IsOfficialMod) sb.Append(" {").Append(Strip(d.modContentPack.Name)).Append('}');
                    c.Line = sb.ToString();
                    res.Add(c);
                }
                catch (Exception e) { LogOnce("env crop " + d?.defName, e); }
            }
            return res
                .OrderByDescending(c => c.Tag == "food" && (c.Fits || s.YearRound))
                .ThenByDescending(c => c.Tag == "food")
                .ThenByDescending(c => c.NutritionPerDay)
                .ThenBy(c => c.RealDays)
                .ToList();
        }

        static string BestCrops(List<CropInfo> crops)
        {
            var best = crops.Where(c => c.Tag == "food" && c.Fits).Take(3).Select(c => Strip(Label(c.Def)).ToLowerInvariant() + " " + F1(c.RealDays) + "d").ToList();
            if (best.Count == 0) return crops.Any(c => c.Tag == "food") ? "none fits outdoors now (grow indoors)" : "";
            return string.Join(", ", best);
        }

        // ============================ storage ============================
        // Storage buildings: vanilla shelves and any mod storage (Building_Storage subclasses, LWM Deep Storage comps, ...).
        public static bool IsStorageBuilding(ThingDef d)
        {
            try
            {
                if (d == null || d.building == null || d.category != ThingCategory.Building || d.IsFrame || d.IsBlueprint) return false;
                if (d.building.isHopper) return false;
                if (d.thingClass != null && typeof(Building_Storage).IsAssignableFrom(d.thingClass)) return true;
                if (d.comps != null)
                    foreach (var c in d.comps)
                    {
                        string n = c?.compClass?.Name;
                        if (n != null && n.IndexOf("DeepStorage", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    }
            }
            catch { }
            return false;
        }

        // Stacks per cell: max of building.maxItemsInCell and LWM Deep Storage's maxNumberStacks (reflection, no hard reference).
        public static int StacksPerCell(ThingDef d)
        {
            int n = 1;
            try { n = Math.Max(1, d.building.maxItemsInCell); } catch { }
            try
            {
                if (d.comps != null)
                    foreach (var c in d.comps)
                    {
                        if (c == null) continue;
                        var f = c.GetType().GetField("maxNumberStacks");
                        if (f != null && f.GetValue(c) is int m && m > n) n = m;
                    }
            }
            catch { }
            return n;
        }

        public static string StorageDefLine(ThingDef d)
        {
            int cells = Math.Max(1, d.size.x * d.size.z);
            int per = StacksPerCell(d);
            string s = d.defName + " (" + Strip(d.label) + ") " + d.size.x + "x" + d.size.z + ", " + cells * per + " stacks";
            if (d.modContentPack != null && !d.modContentPack.IsOfficialMod) s += " {" + Strip(d.modContentPack.Name) + "}";
            return s;
        }

        static List<string> StorageLines(Map map)
        {
            var res = new List<string>();
            var buildable = DefDatabase<ThingDef>.AllDefsListForReading
                .Where(d => IsStorageBuilding(d) && d.designationCategory != null && d.IsResearchFinished)
                .Take(12).Select(StorageDefLine).ToList();
            res.Add("buildable: " + (buildable.Count == 0 ? "none researched yet (stockpile zones only)" : string.Join("; ", buildable)));

            var zones = map.zoneManager.AllZones.OfType<Zone_Stockpile>().ToList();
            if (zones.Count == 0) res.Add("stockpile zones: none");
            else res.Add("stockpile zones: " + string.Join("; ", zones.Take(10).Select(z => Strip(z.label) + " " + z.Cells.Count + " cells, " + z.settings.Priority.ToString().ToLowerInvariant() + FreezerTag(z.Cells.Count > 0 ? z.Cells[0] : IntVec3.Invalid, map)))
                          + (zones.Count > 10 ? "; +" + (zones.Count - 10) + " more" : ""));

            var groups = map.listerBuildings.allBuildingsColonist.OfType<Building_Storage>().GroupBy(b => b.def).ToList();
            if (groups.Count > 0)
                res.Add("storage buildings: " + string.Join("; ", groups.Take(10).Select(g => g.Count() + "x " + Strip(Label(g.Key)))));
            return res;
        }

        static string FreezerTag(IntVec3 c, Map map)
        {
            var room = RoomOf(c, map);
            if (room == null || room.UsesOutdoorTemperature) return "";
            float t = room.Temperature;
            return t < 0f ? " (freezer " + Temp(t) + ")" : " (indoor " + Temp(t) + ")";
        }

        static Room RoomOf(IntVec3 c, Map map)
        {
            try { return c.IsValid && c.InBounds(map) ? c.GetRoom(map) : null; } catch { return null; }
        }

        static bool HasFreezer(Map map)
        {
            foreach (var z in map.zoneManager.AllZones)
            {
                if (!(z is Zone_Stockpile) || z.Cells.Count == 0) continue;
                var r = RoomOf(z.Cells[0], map);
                if (r != null && !r.UsesOutdoorTemperature && r.Temperature < 0f) return true;
            }
            foreach (var b in map.listerBuildings.allBuildingsColonist)
            {
                if (!(b is Building_Storage)) continue;
                var r = RoomOf(b.Position, map);
                if (r != null && !r.UsesOutdoorTemperature && r.Temperature < 0f) return true;
            }
            return false;
        }

        static string StorageHint(Map map, SeasonInfo s)
        {
            var hints = new List<string>();
            bool anyZone = map.zoneManager.AllZones.Any(z => z is Zone_Stockpile);
            bool anyShelf = map.listerBuildings.allBuildingsColonist.Any(b => b is Building_Storage);
            if (!anyZone && !anyShelf) hints.Add("no stockpile zone or shelf: items lie around and rot/deteriorate");
            // A freezer only matters if it ever gets warm enough for food to rot.
            if (s.MaxYearTemp > 0f && !IsSpace(map) && !HasFreezer(map))
                hints.Add("no freezer (roofed room with a cooler below 0C holding a stockpile): food rots");
            return string.Join("; ", hints);
        }

        // ============================ safety ============================
        static bool SkipForTrapCheck(Pawn p)
        {
            if (p == null || !p.Spawned || p.Dead || p.Downed) return true;
            if (p.Drafted) return true;
            try { if (p.InBed()) return true; } catch { }
            if (p.IsPrisonerOfColony) return true;
            if (p.RaceProps != null && p.RaceProps.Animal)
            {
                try { if (p.roping != null && p.roping.IsRoped) return true; } catch { }
                try { if (AnimalPenUtility.GetCurrentPenOf(p, false) != null) return true; } catch { }
            }
            return false;
        }

        static string Who(Pawn p)
        {
            string name = Label(p);
            string kind = "";
            try
            {
                if (p.RaceProps.Animal) kind = Strip(p.KindLabel);
                else if (p.IsColonyMech) kind = "mech";
                else if (p.IsSlaveOfColony) kind = "slave";
                else kind = "colonist";
            }
            catch { }
            return name + " (" + kind + ", id " + p.thingIDNumber + ")";
        }

        static void TrappedPawns(Map map, List<string> res)
        {
            var colonists = map.mapPawns.FreeColonistsSpawned.Where(c => c != null && !c.Downed && !c.Dead).ToList();
            foreach (var p in map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).ToList())
            {
                if (SkipForTrapCheck(p)) continue;
                bool isHumanColonist = p.IsColonist && !p.IsSlaveOfColony;
                if (!(isHumanColonist || p.IsSlaveOfColony || p.RaceProps.Animal || p.IsColonyMech)) continue;
                bool ok = false;
                try { ok = p.CanReachMapEdge(); } catch { ok = true; }
                if (!ok)
                    foreach (var c in colonists)
                    {
                        if (c == p) continue;
                        try { if (p.CanReach(c, PathEndMode.Touch, Danger.Deadly)) { ok = true; break; } } catch { ok = true; break; }
                    }
                if (!ok)
                    res.Add(Who(p) + " at " + CellText(p.Position) + " cannot reach the colony or the map edge - a wall or blueprint may have enclosed it; open/add a door or deconstruct a wall");
                if (res.Count >= 12) return;
            }
        }

        // Cheap heuristic: flood-fill (max 600 cells) from each player pawn treating walls-to-be (blueprints/frames of
        // impassable, non-door buildings) as blocked. A small closed pocket that touches such a blueprint = enclosed once built.
        static void EnclosedByBlueprints(Map map, List<string> res)
        {
            var blocked = new HashSet<IntVec3>();
            void AddBlock(Thing t)
            {
                var td = t?.def?.entityDefToBuild as ThingDef;
                if (td == null || td.IsDoor || td.passability != Traversability.Impassable) return;
                foreach (var c in t.OccupiedRect()) blocked.Add(c);
            }
            foreach (var t in map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint)) if (t.Faction == Faction.OfPlayer) AddBlock(t);
            foreach (var t in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame)) if (t.Faction == Faction.OfPlayer) AddBlock(t);
            if (blocked.Count == 0) return;

            const int Limit = 600;
            var seen = new HashSet<IntVec3>();
            var queue = new Queue<IntVec3>();
            foreach (var p in map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).ToList())
            {
                if (res.Count >= 12) return;
                if (SkipForTrapCheck(p)) continue;
                if (!(p.IsColonist || p.RaceProps.Animal || p.IsColonyMech)) continue;
                var start = p.Position;
                // only near blueprints
                bool near = false;
                foreach (var b in blocked) if ((b - start).LengthHorizontalSquared <= 30 * 30) { near = true; break; }
                if (!near) continue;
                seen.Clear(); queue.Clear();
                seen.Add(start); queue.Enqueue(start);
                bool touched = false, open = false;
                while (queue.Count > 0)
                {
                    var c = queue.Dequeue();
                    if (seen.Count > Limit) { open = true; break; }
                    for (int i = 0; i < 4; i++)
                    {
                        var n = c + GenAdj.CardinalDirections[i];
                        if (!n.InBounds(map)) { open = true; break; }
                        if (seen.Contains(n)) continue;
                        if (blocked.Contains(n)) { touched = true; continue; }
                        if (!n.Walkable(map)) continue;
                        seen.Add(n); queue.Enqueue(n);
                    }
                    if (open) break;
                }
                if (!open && touched)
                    res.Add(Who(p) + " at " + CellText(start) + " will be enclosed in a " + seen.Count + "-cell area once the planned walls are built (no door planned) - add a door blueprint or move it out first");
            }
        }

        static List<string> BedWarnings(Map map)
        {
            var res = new List<string>();
            var noBed = new List<string>();
            var outdoors = new List<string>();
            foreach (var p in map.mapPawns.FreeColonistsSpawned)
            {
                if (p == null || p.ownership == null) continue;
                var bed = p.ownership.OwnedBed;
                if (bed == null) { noBed.Add(Label(p)); continue; }
                var room = RoomOf(bed.Position, map);
                if (room == null || room.PsychologicallyOutdoors || room.OpenRoofCount > 0) outdoors.Add(Label(p));
            }
            if (noBed.Count > 0) res.Add("no bed: " + string.Join(", ", noBed.Take(8)) + (noBed.Count > 8 ? " +" + (noBed.Count - 8) : "") + " (sleeping on the ground gives a mood penalty)");
            if (outdoors.Count > 0) res.Add("bed not in a roofed room: " + string.Join(", ", outdoors.Take(8)) + " (build walls + roof around the beds)");
            return res;
        }

        static List<string> TemperatureWarnings(Map map)
        {
            var res = new List<string>();
            foreach (var p in map.mapPawns.FreeColonistsSpawned)
            {
                if (p == null || p.Dead) continue;
                try
                {
                    float t = p.AmbientTemperature;
                    var safe = p.SafeTemperatureRange();
                    var hypo = p.health?.hediffSet?.GetFirstHediffOfDef(HediffDefOf.Hypothermia);
                    var heat = p.health?.hediffSet?.GetFirstHediffOfDef(HediffDefOf.Heatstroke);
                    if (hypo != null && hypo.Severity >= 0.04f) res.Add(Label(p) + " has hypothermia " + Pct(hypo.Severity) + "% (at " + Temp(t) + ": get warm clothes, a heated room)");
                    else if (heat != null && heat.Severity >= 0.04f) res.Add(Label(p) + " has heatstroke " + Pct(heat.Severity) + "% (at " + Temp(t) + ": cooler room, lighter clothes)");
                    else if (t < safe.min) res.Add(Label(p) + " is at " + Temp(t) + ", below the safe minimum " + Temp(safe.min) + " (hypothermia risk)");
                    else if (t > safe.max) res.Add(Label(p) + " is at " + Temp(t) + ", above the safe maximum " + Temp(safe.max) + " (heatstroke risk)");
                }
                catch { }
            }
            return res;
        }

        // ============================ game conditions ============================
        static readonly HashSet<string> BadConditions = new HashSet<string>
        {
            "ToxicFallout", "VolcanicWinter", "ColdSnap", "HeatWave", "Flashstorm", "SolarFlare", "NoxiousHaze", "PsychicDrone",
            "Eclipse", "Drought", "Darkness", "UnnaturalDarkness", "DeathPall", "BloodRain", "GrayPall", "EMIField", "ToxicSpewer"
        };

        static List<GameCondition> Conditions(Map map)
        {
            var res = new List<GameCondition>();
            var seen = new HashSet<GameConditionDef>();
            void AddFrom(GameConditionManager m)
            {
                if (m?.ActiveConditions == null) return;
                foreach (var c in m.ActiveConditions) if (c?.def != null && seen.Add(c.def)) res.Add(c);
            }
            AddFrom(map.gameConditionManager);
            try { AddFrom(Find.World?.gameConditionManager); } catch { }
            return res;
        }

        static string CondText(GameCondition c)
        {
            string s = Strip(c.LabelCap);
            try { s += c.Permanent ? " (permanent)" : " (" + F1(c.TicksLeft / 60000f) + " days left)"; } catch { }
            return s;
        }

        static string ConditionsShort(Map map)
        {
            var bad = Conditions(map).Where(c => BadConditions.Contains(c.def.defName)).Select(CondText).ToList();
            return bad.Count == 0 ? "" : "conditions: " + string.Join(", ", bad);
        }

        static string ConditionsLong(Map map)
        {
            var list = Conditions(map);
            if (list.Count == 0) return "";
            var parts = new List<string>();
            foreach (var c in list)
            {
                string s = (BadConditions.Contains(c.def.defName) ? "! " : "") + CondText(c);
                switch (c.def.defName)
                {
                    case "ToxicFallout": s += " - keep everyone under roofs, crops outside die"; break;
                    case "VolcanicWinter": s += " - colder and darker, plants grow slower"; break;
                    case "ColdSnap": s += " - outdoor crops may freeze, warm clothes/heaters"; break;
                    case "HeatWave": s += " - coolers, avoid heavy work outdoors"; break;
                    case "SolarFlare": s += " - electricity is down"; break;
                    case "NoxiousHaze": s += " - lung damage outdoors, stay under roofs"; break;
                }
                parts.Add(s);
            }
            return string.Join("; ", parts);
        }
    }
}
