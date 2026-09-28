using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using UnityEngine;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // get_overview, get_alerts, get_letters: the "what is going on in my colony" reads.
    [RimlingToolProvider]
    public static class OverviewTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "get_overview",
                Category = ReadCategory,
                Description = "One-call summary of the current colony map: date/season/weather/temperature, colonists (id, name, mood %, health %, job), prisoners, animals, " +
                              "wealth, food in colonist-days, silver/medicine, active threats, alert labels, the last letters, current research and power. " +
                              "Use it to get your bearings before giving advice; drill down with get_colonists, get_alerts, get_research etc.",
                ParametersSchema = Schema.Object()
                    .Prop("workforce_detail", Schema.Boolean("List every player-faction actor (colonists, mechs, animals) with observed work in workCapacity.workforce (default false: counts only)."))
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => Overview(a?.GetBool("workforce_detail") == true)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "get_alerts",
                Category = ReadCategory,
                Description = "List the active alerts on the right side of the screen (e.g. 'Need warm clothes', 'Colonist needs rescue') with a short explanation and the affected things (ids). " +
                              "Use it when the player asks what is wrong or what to fix first.",
                ParametersSchema = Schema.Object().ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => Alerts()
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "get_letters",
                Category = ReadCategory,
                Description = "Recent letters (the envelopes on the right: raids, quests, deaths, visitors...) with their text, newest first, plus older archived entries. " +
                              "Use it to explain recent events.",
                ParametersSchema = Schema.Object()
                    .Prop("count", Schema.Integer("How many entries (default 8).", 1, 30))
                    .Prop("include_archive", Schema.Boolean("Also include archived (dismissed) letters and messages (default true)."))
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => Letters(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "dismiss_letters",
                Category = Category,
                Description = "Close letters (envelopes on the right) you have read and handled, like right-clicking them, so they are not handled twice. " +
                              "ids from get_letters, or \"all\" for every dismissable letter. Letters that still need a choice (some quests, requests) " +
                              "cannot be dismissed and are skipped; closed letters stay readable in the archive (get_letters include_archive).",
                ParametersSchema = Schema.Object()
                    .Prop("letters", Schema.Array(Schema.String("Letter id from get_letters, or \"all\"."), "Letters to close.", 40), true)
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Execute = (ctx, a) => Dismiss(a)
            });
        }

        // ---------------- shared bits (also used by get_screen/overview) ----------------
        static AccessTools.FieldRef<AlertsReadout, List<Alert>> activeAlertsRef;

        public static List<Alert> ActiveAlerts()
        {
            var res = new List<Alert>();
            try
            {
                if (Current.ProgramState != ProgramState.Playing) return res;
                var root = Find.UIRoot as UIRoot_Play;
                if (root?.alerts == null) return res;
                if (activeAlertsRef == null) activeAlertsRef = AccessTools.FieldRefAccess<AlertsReadout, List<Alert>>("activeAlerts");
                var list = activeAlertsRef(root.alerts);
                if (list != null) res.AddRange(list.Where(x => x != null));
            }
            catch (Exception e) { LogOnce("active alerts", e); }
            return res;
        }

        static string AlertLabel(Alert a)
        {
            try { return Strip(a.Label); } catch { return a.GetType().Name; }
        }

        public static List<string> Threats(Map map, out int total)
        {
            total = 0;
            var res = new List<string>();
            try
            {
                var counts = new Dictionary<string, int>();
                foreach (var t in map.attackTargetsCache.TargetsHostileToColony.ToList())
                {
                    if (t == null || !GenHostility.IsActiveThreatToPlayer(t)) continue;
                    var th = t.Thing;
                    if (th == null) continue;
                    string key = th is Pawn p ? Strip(p.KindLabel) : Strip(th.def.label);
                    counts[key] = counts.TryGetValue(key, out int c) ? c + 1 : 1;
                    total++;
                }
                foreach (var kv in counts.OrderByDescending(k => k.Value)) res.Add(kv.Value + "x " + kv.Key);
            }
            catch (Exception e) { LogOnce("threats", e); }
            return res;
        }

        // Majestas logic: all human-edible nutrition lying on the map (meals, raw food, paste...) / 1.6 per colonist-day.
        public static JsonValue Food(Map map) => ColonyNutrition.Read(map).Data();

        static JsonValue Power(Map map)
        {
            try
            {
                float gain = 0f, stored = 0f;
                int batteries = 0, consumers = 0;
                foreach (var net in map.powerNetManager.AllNetsListForReading)
                {
                    if (net == null || (net.powerComps.Count == 0 && net.batteryComps.Count == 0)) continue;
                    gain += net.CurrentEnergyGainRate();
                    stored += net.CurrentStoredEnergy();
                    batteries += net.batteryComps.Count;
                    consumers += net.powerComps.Count;
                }
                if (consumers == 0 && batteries == 0) return null;
                var o = JsonValue.NewObject().Set("surplusWatts", (int)Math.Round(gain / CompPower.WattsToWattDaysPerTick));
                if (batteries > 0) o.Set("storedWd", (int)Math.Round(stored)).Set("batteries", batteries);
                return o;
            }
            catch (Exception e) { LogOnce("power", e); return null; }
        }

        // ---------------- get_overview ----------------
        static ToolResult Overview(bool workforceDetail = false)
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            var o = JsonValue.NewObject();
            try { o.Set("colony", Strip(Faction.OfPlayer.Name)); } catch { }
            try
            {
                long abs = Find.TickManager.TicksAbs;
                Vector2 longLat = Find.WorldGrid.LongLatOf(map.Tile);
                o.Set("date", Strip(GenDate.DateFullStringAt(abs, longLat)));
                o.Set("hour", GenLocalDate.HourOfDay(map));
                o.Set("day", GenDate.DaysPassed);
                o.Set("season", GenLocalDate.Season(map).LabelCap());
                o.Set("quadrum", GenDate.Quadrum(abs, longLat.x).Label());
                o.Set("year", GenLocalDate.Year(map));
            }
            catch (Exception e) { LogOnce("overview date", e); }
            try { o.Set("weather", Strip(map.weatherManager.curWeather.LabelCap)); } catch { }
            try { o.Set("outdoorTempC", (int)Math.Round(map.mapTemperature.OutdoorTemp)); } catch { }
            try
            {
                var conds = map.gameConditionManager.ActiveConditions.Select(c => Strip(c.LabelCap)).ToList();
                if (conds.Count > 0) o["conditions"] = StrArray(conds);
            }
            catch { }

            try
            {
                var cols = map.mapPawns.FreeColonists;
                var arr = JsonValue.NewArray();
                foreach (var p in cols.Take(20)) arr.Add(PawnInfo.Brief(p));
                o.Set("colonistCount", cols.Count);
                o["colonists"] = arr;
                if (cols.Count > 20) o.Set("colonistsNotListed", cols.Count - 20);
                int away = GameCompat.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists.Count(p => p.MapHeld != map);
                if (away > 0) o.Set("colonistsElsewhere", away);
                o.Set("prisoners", map.mapPawns.PrisonersOfColonySpawned.Count);
                int slaves = map.mapPawns.SlavesOfColonySpawned.Count;
                if (slaves > 0) o.Set("slaves", slaves);
                o.Set("animals", map.mapPawns.SpawnedColonyAnimals.Count);
#if RW15_OR_NEWER
                int mechs = map.mapPawns.SpawnedColonyMechs.Count;
#else
                int mechs = map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).Count(x => x.RaceProps.IsMechanoid);
#endif
                if (mechs > 0) o.Set("mechs", mechs);
            }
            catch (Exception e) { LogOnce("overview pawns", e); }

            try { o.Set("wealth", (int)Math.Round(map.wealthWatcher.WealthTotal)); } catch { }
            o["food"] = Food(map);
            o["workCapacity"] = WorkCapacity.Summary(map, null, workforceDetail);
            o["priorityGaps"] = Rimling.Brain.AutopilotAssessment.Gaps(map);
            o["pawnStates"] = AutopilotTelemetry.Pawns();
            o.Set("generation", AgentTurnContext.GameGeneration).Set("map", map.uniqueID).Set("revision", AutopilotState.DangerRevision);
            try
            {
                o.Set("silver", map.resourceCounter.Silver);
                o.Set("medicine", map.resourceCounter.GetCountIn(ThingCategoryDefOf.Medicine));
            }
            catch { }

            var threats = Threats(map, out int threatCount);
            o["threats"] = StrArray(threats);

            var alerts = ActiveAlerts();
            o["alerts"] = StrArray(alerts.OrderByDescending(x => (int)x.Priority).Take(15).Select(AlertLabel));

            try
            {
                var letters = Find.LetterStack.LettersListForReading;
                var ll = new List<string>();
                for (int i = letters.Count - 1; i >= 0 && ll.Count < 5; i--) ll.Add(Strip(letters[i].Label.Resolve()));
                o["recentLetters"] = StrArray(ll);
            }
            catch { }

            try
            {
                var proj = Find.ResearchManager.GetProject();
                o.Set("research", proj == null ? "none" : Strip(proj.LabelCap) + " " + Pct(proj.ProgressPercent) + "%");
            }
            catch { }

            var power = Power(map);
            if (power != null) o["power"] = power;

            string text = "Colony overview: " + (o.GetInt("colonistCount") + " colonists, ") +
                          (threatCount > 0 ? threatCount + " active threats, " : "no threats, ") + alerts.Count + " alerts.";
            return ToolResult.Success(text, o);
        }

        // ---------------- get_alerts ----------------
        static ToolResult Alerts()
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            var list = ActiveAlerts().OrderByDescending(x => (int)x.Priority).ToList();
            var arr = JsonValue.NewArray();
            int used = 0;
            foreach (var a in list.Take(25))
            {
                var o = JsonValue.NewObject().Set("label", AlertLabel(a)).Set("priority", a.Priority.ToString().ToLowerInvariant());
                try { o.Set("explanation", Trunc(Strip(a.GetExplanation().Resolve()), 320)); } catch (Exception e) { LogOnce("alert explanation " + a.GetType().Name, e); }
                try
                {
                    var rep = a.GetReport();
                    var targets = JsonValue.NewArray();
                    if (rep.AllCulprits != null)
                    {
                        foreach (var t in rep.AllCulprits)
                        {
                            if (targets.Count >= 5) break;
                            if (!t.IsValid) continue;
                            if (t.HasThing) targets.Add(JsonValue.NewObject().Set("id", t.Thing.thingIDNumber).Set("label", Label(t.Thing)));
                            else if (t.Cell.IsValid) targets.Add(JsonValue.NewObject().Set("cell", Pos(t.Cell)));
                        }
                    }
                    if (targets.Count > 0) o["targets"] = targets;
                }
                catch (Exception e) { LogOnce("alert report " + a.GetType().Name, e); }
                if (!AddWithBudget(arr, o, ref used)) break;
            }
            var data = JsonValue.NewObject();
            data["alerts"] = arr;
            if (list.Count > arr.Count) data["notListed"] = StrArray(list.Skip(arr.Count).Select(AlertLabel));
            return ToolResult.Success(list.Count == 0 ? "No active alerts." : list.Count + " active alerts.", data);
        }

        // ---------------- get_letters ----------------
        static ToolResult Dismiss(JsonValue a)
        {
            var want = a.GetStringList("letters") ?? new List<string>();
            if (want.Count == 0) return ToolResult.Fail("invalid_args", "letters is required (ids or \"all\").");
            bool all = want.Any(w => string.Equals(w.Trim(), "all", StringComparison.OrdinalIgnoreCase));
            var live = Find.LetterStack.LettersListForReading.ToList();
            int closed = 0; var skipped = new List<string>(); var labels = new List<string>();
            foreach (var l in live)
            {
                if (l == null) continue;
                if (!all && !want.Any(w => w.Trim() == l.ID.ToString())) continue;
                bool can = true;
                try { can = l.CanDismissWithRightClick; } catch { }
                if (!can) { skipped.Add(Strip(l.Label.Resolve())); continue; }
                Find.LetterStack.RemoveLetter(l);
                labels.Add(Strip(l.Label.Resolve()));
                closed++;
            }
            var r = closed == 0 && skipped.Count == 0
                ? ToolResult.Success("No matching open letters.")
                : ToolResult.Success("Closed " + closed + " letter(s)" + (skipped.Count > 0 ? "; still need a decision: " + string.Join(", ", skipped.ToArray()) : "") + ".");
            if (closed > 0) r.WithChange(Tx("ChangeLettersClosed", closed));
            return r;
        }

        static ToolResult Letters(JsonValue a)
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            int count = Mathf.Clamp(a.GetInt("count", 8), 1, 30);
            bool includeArchive = a.GetBool("include_archive", true);
            int now = Find.TickManager.TicksGame;
            var arr = JsonValue.NewArray();
            int used = 0;
            bool full = false;
            var seen = new HashSet<object>();

            var live = Find.LetterStack.LettersListForReading;
            for (int i = live.Count - 1; i >= 0 && arr.Count < count && !full; i--)
            {
                var l = live[i];
                if (l == null) continue;
                seen.Add(l);
                var o = JsonValue.NewObject().Set("id", l.ID).Set("label", Strip(l.Label.Resolve())).Set("type", l.def?.defName ?? "?")
                    .Set("hoursAgo", Math.Max(0, (now - l.arrivalTick) / GenDate.TicksPerHour)).Set("unread", true);
                try { if (l is ChoiceLetter cl) o.Set("text", Trunc(Strip(cl.Text.Resolve()), 400)); } catch { }
                if (!AddWithBudget(arr, o, ref used)) full = true;
            }

            if (includeArchive && arr.Count < count && !full)
            {
                try
                {
                    var arch = Find.Archive.ArchivablesListForReading
                        .Where(x => x != null && !seen.Contains(x))
                        .OrderByDescending(x => x.CreatedTicksGame)
                        .Take(count - arr.Count);
                    foreach (var x in arch)
                    {
                        var o = JsonValue.NewObject().Set("label", Trunc(Strip(x.ArchivedLabel), 160))
                            .Set("type", x is Letter lt ? (lt.def?.defName ?? "letter") : "message")
                            .Set("hoursAgo", Math.Max(0, (now - x.CreatedTicksGame) / GenDate.TicksPerHour));
                        if (x is ChoiceLetter cl) { try { o.Set("text", Trunc(Strip(cl.Text.Resolve()), 300)); } catch { } }
                        if (!AddWithBudget(arr, o, ref used)) break;
                    }
                }
                catch (Exception e) { LogOnce("archive", e); }
            }
            var data = JsonValue.NewObject();
            data["letters"] = arr;
            return ToolResult.Success(arr.Count == 0 ? "No letters yet." : arr.Count + " letters/messages, newest first.", data);
        }
    }
}
