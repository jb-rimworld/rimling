using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace Rimling.Core.Compat
{
    // Differences between the RimWorld versions Rimling builds for (1.4, 1.5, 1.6; symbols RW14/RW15/RW16 and
    // RW15_OR_NEWER/RW16_OR_NEWER, set by RimVersion in Rimling.csproj). Version-specific code stays next to its
    // feature behind #if; this file only holds shared wrappers, ports of newer vanilla helpers and stand-ins for
    // types and members older versions lack. On 1.6 every wrapper forwards to the game's own member.
    public static class GameCompat
    {
        public static PawnPath PlayerOrderPath(Pawn pawn, IntVec3 from, LocalTargetInfo target, PathEndMode mode)
        {
#if RW16_OR_NEWER
            return pawn.Map.pathFinder.FindPathNow(from, target, TraverseParms.For(pawn, Danger.Some), peMode: mode);
#else
            return pawn.Map.pathFinder.FindPath(from, target, TraverseParms.For(pawn, Danger.Some), mode);
#endif
        }

#if RW17
        public const string GameVersion = "1.7";
#elif RW16
        public const string GameVersion = "1.6";
#elif RW15
        public const string GameVersion = "1.5";
#else
        public const string GameVersion = "1.4";
#endif

        // ---------- areas ----------

        // 1.6 added Area.Clear, Area_Allowed.SetLabel/SetColor and renamed SnowClear to SnowOrSandClear.
        // Cell by cell on every version: the indexer notifies pathfinding and regions, Area.Clear() (1.6) does not.
        public static void AreaClear(Area a)
        {
            foreach (var c in new List<IntVec3>(a.ActiveCells)) a[c] = false;
        }

        public static void AreaSetLabel(Area_Allowed a, string label)
        {
#if RW16
            a.SetLabel(label);
#else
            try { HarmonyLib.AccessTools.Field(typeof(Area_Allowed), "labelInt")?.SetValue(a, label); } catch { }
#endif
        }

        public static void AreaSetColor(Area_Allowed a, UnityEngine.Color color)
        {
#if RW16
            a.SetColor(color);
#else
            try { HarmonyLib.AccessTools.Field(typeof(Area_Allowed), "colorInt")?.SetValue(a, color); } catch { }
#endif
        }

        public static Area SnowClearArea(AreaManager m) =>
#if RW16
            m.SnowOrSandClear;
#else
            m.SnowClear;
#endif

        // ---------- world view ----------

        // 1.6: WorldSelected = the world map is open, DrawingMap = the colony map is drawn (also under a background
        // planet). Before 1.6 there is no background mode: WorldRenderedNow means the world map is open.
        public static bool WorldSelected =>
#if RW16
            WorldRendererUtility.WorldSelected;
#else
            WorldRendererUtility.WorldRenderedNow;
#endif

        public static bool DrawingMap =>
#if RW16
            WorldRendererUtility.DrawingMap;
#else
            !WorldRendererUtility.WorldRenderedNow;
#endif

        // ---------- pawns ----------

        // 1.6 renamed PawnsFinder's "TravelingTransportPods" lists to "TravellingTransporters".
#if RW16
        public static List<Pawn> AllMapsCaravansAndTravellingTransporters_Alive => PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive;
        public static List<Pawn> AllMapsCaravansAndTravellingTransporters_Alive_OfPlayerFaction => PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_OfPlayerFaction;
        public static List<Pawn> AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists => PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists;
        public static List<Pawn> AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists_NoSuspended => PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists_NoSuspended;
#else
        public static List<Pawn> AllMapsCaravansAndTravellingTransporters_Alive => PawnsFinder.AllMapsCaravansAndTravelingTransportPods_Alive;
        public static List<Pawn> AllMapsCaravansAndTravellingTransporters_Alive_OfPlayerFaction => PawnsFinder.AllMapsCaravansAndTravelingTransportPods_Alive_OfPlayerFaction;
        public static List<Pawn> AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists => PawnsFinder.AllMapsCaravansAndTravelingTransportPods_Alive_FreeColonists;
        public static List<Pawn> AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists_NoSuspended => PawnsFinder.AllMapsCaravansAndTravelingTransportPods_Alive_FreeColonists_NoSuspended;
#endif

        // 1.6 "subhuman" (ghouls etc.) was "mutant" in 1.5; 1.4 has neither (Anomaly came with 1.5).
        public static bool IsColonySubhuman(Pawn p)
        {
#if RW16
            return p.IsColonySubhuman;
#elif RW15
            return p.IsColonyMutant;
#else
            return false;
#endif
        }

        public static bool IsColonySubhumanPlayerControlled(Pawn p)
        {
#if RW16
            return p.IsColonySubhumanPlayerControlled;
#elif RW15
            return p.IsColonyMutantPlayerControlled;
#else
            return false;
#endif
        }

        // ---------- quests ----------

        // Ticks until an offered quest expires, -1 = never (1.6 property; a counting field before).
        public static int TicksUntilExpiry(Quest q)
        {
#if RW16
            return q.TicksUntilExpiry;
#else
            return q.ticksUntilAcceptanceExpiry;
#endif
        }

        // ---------- map ----------

        // 1.6's RCellFinder.TryFindClosestEdgeCellTo, ported for older versions: a random edge cell of the nearest
        // region (through doors) that touches the map edge.
        public static bool TryFindClosestEdgeCellTo(IntVec3 root, Map map, out IntVec3 result)
        {
#if RW16
            return RCellFinder.TryFindClosestEdgeCellTo(root, map, out result);
#else
            result = IntVec3.Invalid;
            Region region = root.GetRegion(map);
            if (region == null) return false;
            TraverseParms traverseParms = TraverseParms.For(TraverseMode.PassDoors);
            Region exitRegion = null;
            RegionTraverser.BreadthFirstTraverse(region, (from, r) => r.Allows(traverseParms, false), r =>
            {
                if (!r.touchesMapEdge) return false;
                exitRegion = r;
                return true;
            });
            if (exitRegion == null) return false;
            return CellFinder.TryFindRandomEdgeCellWith(c => Equals(c.GetRegion(map), exitRegion), map, 0f, out result);
#endif
        }

        // The game is paused by an open window, a long event etc. although its speed is not "paused". Before 1.6
        // TickManager.Paused already includes these, so this is exact whenever the speed is not paused.
        public static bool ForcePaused(TickManager tm)
        {
#if RW16
            return tm.ForcePaused;
#else
            return tm.Paused && tm.CurTimeSpeed != TimeSpeed.Paused;
#endif
        }

        // A world tile's biome (1.6: PrimaryBiome, tiles can have several).
        public static BiomeDef PrimaryBiome(Tile tile)
        {
#if RW16
            return tile?.PrimaryBiome;
#else
            return tile?.biome;
#endif
        }

#if !RW15_OR_NEWER
        // ---------- 1.4 ports of 1.5 helpers ----------

        // 1.5's Designator_ZoneAdd.IsZoneableCell.
        public static AcceptanceReport IsZoneableCell(IntVec3 c, Map map)
        {
            if (!c.InBounds(map)) return false;
            if (c.Fogged(map)) return false;
            if (c.InNoZoneEdgeArea(map)) return "TooCloseToMapEdge".Translate();
            foreach (Thing t in map.thingGrid.ThingsAt(c))
                if (!t.def.CanOverlapZones) return false;
            return true;
        }

        // 1.5's StartingPawnUtility.RandomizePawn (1.4 had it inside Page_ConfigureStartingPawns).
        public static void RandomizeStartingPawn(int pawnIndex)
        {
            if (!TutorSystem.AllowAction("RandomizePawn")) return;
            int tries = 0;
            do
            {
                Pawn pawn = Find.GameInitData.startingAndOptionalPawns[pawnIndex];
                SpouseRelationUtility.Notify_PawnRegenerated(pawn);
                StartingPawnUtility.RandomizeInPlace(pawn);
                tries++;
            }
            while (tries <= 20 && !StartingPawnUtility.WorkTypeRequirementsSatisfied());
            TutorSystem.Notify_Event("RandomizePawn");
        }

#endif
#if !RW16
        // ---------- HTTP without System.Net.Http ----------

        // RimWorld 1.4/1.5 do not ship System.Net.Http.dll, so Core.Http and Voice.VoiceHttp use HttpWebRequest
        // (System.dll) there. Same contract as their HttpClient path: a non-2xx answer returns Status and Body
        // without Error; the whole request is bounded by timeoutMs and aborted on cancel. WORKER THREAD.
        public static HttpResult HttpSend(string method, string url, byte[] body, string contentType,
            Dictionary<string, string> headers, int timeoutMs, bool binary, CancellationToken cancel)
        {
            var result = new HttpResult();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool timedOut = false;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.AllowAutoRedirect = true;
                try
                {
                    var sp = req.ServicePoint;
                    sp.Expect100Continue = false;
                    if (sp.ConnectionLimit < 16) sp.ConnectionLimit = 16;   // model probes run in parallel; the default is 2
                }
                catch { }
                if (headers != null)
                    foreach (var kv in headers)
                    {
                        if (kv.Key == null || kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
                        SetHeader(req, kv.Key, kv.Value);
                    }
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    cts.CancelAfter(timeoutMs);
                    using (cts.Token.Register(() => { timedOut = !cancel.IsCancellationRequested; try { req.Abort(); } catch { } }))
                    {
                        if (body != null)
                        {
                            req.ContentType = contentType;
                            req.ContentLength = body.Length;
                            using (var rs = req.GetRequestStream()) rs.Write(body, 0, body.Length);
                        }
                        HttpWebResponse resp;
                        try { resp = (HttpWebResponse)req.GetResponse(); }
                        catch (WebException we) when (we.Response is HttpWebResponse errResp) { resp = errResp; }
                        using (resp)
                        {
                            result.Status = (int)resp.StatusCode;
                            string rawType = resp.ContentType;
                            result.ContentType = MediaType(rawType);
                            foreach (string k in resp.Headers.AllKeys) result.Headers[k] = resp.Headers[k];
                            byte[] data;
                            using (var s = resp.GetResponseStream())
                            using (var ms = new MemoryStream())
                            {
                                if (s != null) s.CopyTo(ms);
                                data = ms.ToArray();
                            }
                            bool isBinary = binary && result.Status >= 200 && result.Status < 300 && (result.ContentType == null || !result.ContentType.Contains("json"));
                            if (isBinary) result.Bytes = data;
                            else result.Body = Decode(data, rawType);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                if (cancel.IsCancellationRequested) result.Error = "cancelled";
                else if (timedOut || (e is WebException w && w.Status == WebExceptionStatus.Timeout)) result.Error = "timeout after " + (timeoutMs / 1000) + " s";
                else result.Error = (e.InnerException ?? e).Message;
            }
            result.LatencyMs = sw.Elapsed.TotalMilliseconds;
            return result;
        }

        // HttpWebRequest refuses some headers in its collection; those have properties or are managed by it.
        static void SetHeader(HttpWebRequest req, string name, string value)
        {
            switch (name.ToLowerInvariant())
            {
                case "accept": req.Accept = value; return;
                case "user-agent": req.UserAgent = value; return;
                case "referer": req.Referer = value; return;
                case "connection": case "content-length": case "expect": case "host": case "date":
                case "range": case "transfer-encoding": case "if-modified-since": case "proxy-connection":
                    return;
            }
            try { req.Headers[name] = value; } catch { }
        }

        static string MediaType(string contentType)
        {
            if (string.IsNullOrEmpty(contentType)) return null;
            int semi = contentType.IndexOf(';');
            var t = (semi >= 0 ? contentType.Substring(0, semi) : contentType).Trim();
            return t.Length == 0 ? null : t;
        }

        // Like HttpContent.ReadAsStringAsync: a byte-order mark wins, then the charset parameter, else UTF-8.
        static string Decode(byte[] data, string contentType)
        {
            if (data == null || data.Length == 0) return "";
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) return Encoding.UTF8.GetString(data, 3, data.Length - 3);
            Encoding enc = Encoding.UTF8;
            int i = contentType?.IndexOf("charset=", StringComparison.OrdinalIgnoreCase) ?? -1;
            if (i >= 0)
            {
                var cs = contentType.Substring(i + 8).Split(';')[0].Trim().Trim('"');
                try { if (cs.Length > 0) enc = Encoding.GetEncoding(cs); } catch { }
            }
            return enc.GetString(data) ?? "";
        }
#endif
    }

#if !RW16
    // Extension stand-ins for 1.6 members that older versions lack; call sites stay unchanged (with
    // "using Rimling.Core.Compat;"), and on 1.6 the game's own members are used.
    public static class CompatExtensions
    {
        // Before 1.6 there are no foundations: the affordances are the terrain's.
        public static List<TerrainAffordanceDef> GetAffordances(this IntVec3 c, Map map) => c.GetTerrain(map)?.affordances;

        // Before 1.6 Zone.Delete() always plays the delete sound.
        public static void Delete(this Zone zone, bool playSound) => zone.Delete();
#if !RW15_OR_NEWER

        // 1.4 has a single research slot (ResearchManager.currentProj); 1.5 added knowledge projects (Anomaly).
        public static ResearchProjectDef GetProject(this ResearchManager rm) => rm.currentProj;
        public static void SetCurrentProject(this ResearchManager rm, ResearchProjectDef proj) => rm.currentProj = proj;
        public static void StopProject(this ResearchManager rm, ResearchProjectDef proj) { if (rm.currentProj == proj) rm.currentProj = null; }

        // 1.5's ThingDef.HasComp<T>: the comp class or a subclass of it.
        public static bool HasComp<T>(this ThingDef def) where T : ThingComp
        {
            if (def.comps == null) return false;
            for (int i = 0; i < def.comps.Count; i++)
                if (def.comps[i].compClass == typeof(T) || typeof(T).IsAssignableFrom(def.comps[i].compClass)) return true;
            return false;
        }

        // Skill aptitudes came with 1.5; nothing to refresh before.
        public static void DirtyAptitudes(this Pawn_SkillTracker skills) { }

        // 1.4 keeps the pawn graphics in PawnRenderer.graphics (PawnGraphicSet).
        public static void SetAllGraphicsDirty(this PawnRenderer renderer) => renderer.graphics?.SetAllGraphicsDirty();

        // 1.5's CellRect.GetCenterCellOnEdge.
        public static IntVec3 GetCenterCellOnEdge(this CellRect r, Rot4 rot)
        {
            var c = r.CenterCell;
            if (rot == Rot4.North) return new IntVec3(c.x, c.y, r.maxZ);
            if (rot == Rot4.East) return new IntVec3(r.maxX, c.y, c.z);
            if (rot == Rot4.South) return new IntVec3(c.x, c.y, r.minZ);
            if (rot == Rot4.West) return new IntVec3(r.minX, c.y, c.z);
            return IntVec3.Invalid;
        }
#endif
    }

    // Stand-in for 1.6's RimWorld.Planet.PlanetTile: before 1.6 a world tile is a plain int (one surface layer).
    // Converts implicitly both ways like the real one, so tile code compiles unchanged; layer members do not exist.
    public readonly struct PlanetTile : IEquatable<PlanetTile>
    {
        public readonly int tileId;
        public static readonly PlanetTile Invalid = new PlanetTile(-1);

        public PlanetTile(int tileId) { this.tileId = tileId; }

        public bool Valid => tileId >= 0;
        public Tile Tile => Find.WorldGrid[tileId];

        public bool Equals(PlanetTile other) => tileId == other.tileId;
        public override bool Equals(object obj) => obj is PlanetTile t && Equals(t);
        public override int GetHashCode() => tileId;
        public override string ToString() => tileId.ToString();
        public static bool operator ==(PlanetTile lhs, PlanetTile rhs) => lhs.tileId == rhs.tileId;
        public static bool operator !=(PlanetTile lhs, PlanetTile rhs) => lhs.tileId != rhs.tileId;
        public static implicit operator int(PlanetTile tile) => tile.tileId;
        public static implicit operator PlanetTile(int tileId) => new PlanetTile(tileId);
    }

    // 1.6 moved the drafted-goto helpers here; before, PawnGotoAction was in FloatMenuMakerMap and the goto checks
    // were inline in its GotoLocationOption (same checks as below).
    public static class FloatMenuOptionProvider_DraftedMove
    {
        public static AcceptanceReport PawnCanGoto(Pawn pawn, IntVec3 gotoLoc)
        {
            if (ModsConfig.BiotechActive && pawn.IsColonyMech && !MechanitorUtility.InMechanitorCommandRange(pawn, gotoLoc))
                return "CannotGoOutOfRange".Translate() + ": " + "OutOfCommandRange".Translate();
            if (!pawn.CanReach(gotoLoc, PathEndMode.OnCell, Danger.Deadly))
                return "CannotGoNoPath".Translate();
            return true;
        }

        public static void PawnGotoAction(IntVec3 clickCell, Pawn pawn, IntVec3 gotoLoc) => FloatMenuMakerMap.PawnGotoAction(clickCell, pawn, gotoLoc);
    }
#endif
}
