using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // Compact, model-friendly JSON snapshots of pawns (used by get_overview/get_colonists/get_pawn/get_work_table).
    // Every section is individually guarded so one broken modded pawn part never kills the whole read.
    internal static class PawnInfo
    {
        static AccessTools.FieldRef<Pawn_WorkSettings, DefMap<WorkTypeDef, int>> rawPrioRef;
        static bool rawPrioFailed;

        // Raw stored priority (GetPriority() maps every non-zero value to 3 while manual priorities are off).
        public static int RawPriority(Pawn p, WorkTypeDef w)
        {
            var ws = p?.workSettings;
            if (ws == null || !ws.EverWork) return 0;
            if (!rawPrioFailed)
            {
                try
                {
                    if (rawPrioRef == null) rawPrioRef = AccessTools.FieldRefAccess<Pawn_WorkSettings, DefMap<WorkTypeDef, int>>("priorities");
                    var map = rawPrioRef(ws);
                    if (map != null) return map[w];
                }
                catch (Exception e) { rawPrioFailed = true; LogOnce("raw work priority", e); }
            }
            return ws.GetPriority(w);
        }

        public static List<WorkTypeDef> VisibleWorkTypes()
        {
            var res = new List<WorkTypeDef>();
            foreach (var w in WorkTypeDefsUtility.WorkTypeDefsInPriorityOrder)
            {
                bool vis = w.visible;
                try { vis = w.VisibleCurrently; } catch { }
                if (vis) res.Add(w);
            }
            return res;
        }

        public static string WorkLabel(WorkTypeDef w) => w == null ? "?" : (w.labelShort.NullOrEmpty() ? w.label : w.labelShort).CapitalizeFirst();

        public static string Status(Pawn p)
        {
            if (p.Dead) return "dead";
            if (p.IsPrisonerOfColony) return "prisoner";
            if (p.IsSlaveOfColony) return "slave";
            if (p.IsColonyMech) return "colony mech";
            if (p.Faction == Faction.OfPlayer)
            {
                if (p.RaceProps.Humanlike) return "colonist";
                if (p.RaceProps.Animal) return "colony animal";
                return "colony";
            }
            if (p.HostileTo(Faction.OfPlayer)) return "hostile";
            if (p.RaceProps.Animal) return p.Faction == null ? "wild animal" : "animal (" + p.Faction.Name + ")";
            return p.Faction != null ? "visitor (" + p.Faction.Name + ")" : "neutral";
        }

        public static string Job(Pawn p)
        {
            try { var s = Strip(p.GetJobReport()); return string.IsNullOrEmpty(s) ? null : Trunc(s, 70); }
            catch { return null; }
        }

        public static JsonValue Brief(Pawn p)
        {
            var o = JsonValue.NewObject().Set("id", p.thingIDNumber).Set("name", Label(p));
            try { if (p.needs?.mood != null) o.Set("mood", Pct(p.needs.mood.CurLevelPercentage)); } catch { }
            try { o.Set("health", Pct(p.health.summaryHealth.SummaryHealthPercent)); } catch { }
            var job = Job(p);
            if (job != null) o.Set("job", job);
            AddFlags(p, o);
            return o;
        }

        static void AddFlags(Pawn p, JsonValue o)
        {
            try
            {
                var flags = new List<string>();
                if (p.Downed) flags.Add("downed");
                if (p.Drafted) flags.Add("drafted");
                if (p.InMentalState) flags.Add("mental break: " + Strip(p.MentalStateDef?.label ?? "?"));
                if (p.health?.hediffSet != null && p.health.hediffSet.BleedRateTotal > 0.01f) flags.Add("bleeding");
                if (!p.Spawned && p.ParentHolder != null && !(p.ParentHolder is Map)) flags.Add("not spawned");
                if (flags.Count > 0) o["flags"] = StrArray(flags);
            }
            catch { }
        }

        // detail: brief (for lists) or full (for get_pawn / get_colonists full).
        public static JsonValue Colonist(Pawn p, bool full, bool withSchedule)
        {
            var o = Brief(p);
            try { o.Set("status", Status(p)); } catch { }
            try { if (p.ageTracker != null) o.Set("age", p.ageTracker.AgeBiologicalYears); } catch { }
            try { if (ModsConfig.BiotechActive && p.genes != null) o.Set("xenotype", Strip(p.genes.XenotypeLabelCap)); } catch { }
            try { if (p.Spawned) o["pos"] = Pos(p.Position); } catch { }
            try { if (p.skills != null) o["skills"] = Skills(p, full ? 99 : 3); } catch (Exception e) { LogOnce("pawn skills", e); }
            if (!full) return o;

            try { if (p.story?.traits != null) o["traits"] = StrArray(p.story.traits.allTraits.Select(t => Strip(t.LabelCap))); } catch { }
            try { var w = Work(p); if (w != null) o["work"] = w; } catch (Exception e) { LogOnce("pawn work", e); }
            try { var th = Thoughts(p, 3); if (th != null) o["negativeThoughts"] = th; } catch (Exception e) { LogOnce("pawn thoughts", e); }
            try { var h = Hediffs(p, 6); if (h != null) o["conditions"] = h; } catch (Exception e) { LogOnce("pawn hediffs", e); }
            try { var n = LowNeeds(p); if (n != null) o["lowNeeds"] = n; } catch { }
            try { var r = BreakRisk(p); if (r != null) o.Set("breakRisk", r); } catch { }
            try { var eq = Equipment(p); if (eq != null) o["gear"] = eq; } catch { }
            if (withSchedule) AddDetails(p, o);
            return o;
        }

        public static JsonValue NeedsSummary(Pawn p)
        {
            var o = JsonValue.NewObject().Set("id", p.thingIDNumber).Set("name", Label(p)).Set("status", Status(p));
            try
            {
                var mood = p.needs?.mood;
                var breaker = p.mindState?.mentalBreaker;
                if (mood != null) o.Set("mood", Pct(mood.CurLevelPercentage));
                if (breaker != null) o.Set("minorBreakThreshold", Pct(breaker.BreakThresholdMinor));
                var risk = BreakRisk(p); if (risk != null) o.Set("breakRisk", risk);
                var thoughts = Thoughts(p, 4); if (thoughts != null) o["negativeThoughts"] = thoughts;
                var needs = LowNeeds(p); if (needs != null) o["lowNeeds"] = needs;
                var bed = p.ownership?.OwnedBed;
                if (bed != null) o.Set("bed", bed.thingIDNumber).Set("bedName", Label(bed)); else o.Set("bed", "none");
            }
            catch { }
            return o;
        }

        static void AddDetails(Pawn p, JsonValue o)
        {
            try
            {
                if (p.timetable?.times != null)
                {
                    var sb = new System.Text.StringBuilder(24);
                    foreach (var ta in p.timetable.times) sb.Append(ScheduleLetter(ta));
                    o.Set("schedule", sb.ToString());
                }
            }
            catch { }
            try
            {
                var pol = JsonValue.NewObject();
#if RW15_OR_NEWER
                if (p.outfits != null) pol.Set("apparel", p.outfits.CurrentApparelPolicy?.label ?? "-");
                if (p.foodRestriction != null && p.foodRestriction.Configurable) pol.Set("food", p.foodRestriction.CurrentFoodPolicy?.label ?? "-");
#else
                if (p.outfits != null) pol.Set("apparel", p.outfits.CurrentOutfit?.label ?? "-");
                if (p.foodRestriction != null && p.foodRestriction.Configurable) pol.Set("food", p.foodRestriction.CurrentFoodRestriction?.label ?? "-");
#endif
                if (p.drugs != null) pol.Set("drugs", p.drugs.CurrentPolicy?.label ?? "-");
                if (pol.Count > 0) o["policies"] = pol;
            }
            catch { }
            try
            {
                if (p.playerSettings != null && p.playerSettings.SupportsAllowedAreas)
#if RW15_OR_NEWER
                    o.Set("allowedArea", p.playerSettings.AreaRestrictionInPawnCurrentMap?.Label ?? "unrestricted");
#else
                    o.Set("allowedArea", p.playerSettings.AreaRestriction?.Label ?? "unrestricted");
#endif
            }
            catch { }
            try
            {
                var bed = p.ownership?.OwnedBed;
                if (bed != null) o.Set("bed", bed.thingIDNumber).Set("bedName", Label(bed));
            }
            catch { }
            try
            {
                var bs = new List<string>();
                if (p.story?.Childhood != null) bs.Add(Strip(p.story.Childhood.TitleCapFor(p.gender)));
                if (p.story?.Adulthood != null) bs.Add(Strip(p.story.Adulthood.TitleCapFor(p.gender)));
                if (bs.Count > 0) o["backstory"] = StrArray(bs);
            }
            catch { }
            try { if (ModsConfig.IdeologyActive && p.Ideo != null) o.Set("ideoligion", Strip(p.Ideo.name)); } catch { }
            try
            {
                var inv = p.inventory?.innerContainer;
                if (inv != null && inv.Count > 0)
                    o["inventory"] = StrArray(inv.Take(8).Select(t => Strip(t.LabelCap)));
            }
            catch { }
            try { if (p.workSettings != null && p.workSettings.EverWork) o["incapable"] = StrArray(p.GetDisabledWorkTypes(true).Select(w => WorkLabel(w))); } catch { }
        }

        public static char ScheduleLetter(TimeAssignmentDef ta)
        {
            if (ta == null) return '?';
            if (ta == TimeAssignmentDefOf.Anything) return 'A';
            if (ta == TimeAssignmentDefOf.Work) return 'W';
            if (ta == TimeAssignmentDefOf.Joy) return 'J';
            if (ta == TimeAssignmentDefOf.Sleep) return 'S';
            if (TimeAssignmentDefOf.Meditate != null && ta == TimeAssignmentDefOf.Meditate) return 'M';
            return char.ToUpperInvariant(ta.defName[0]);
        }

        public static JsonValue Skills(Pawn p, int top)
        {
            var list = p.skills.skills
                .Where(s => s != null && s.def != null)
                .OrderByDescending(s => s.TotallyDisabled ? -1 : s.Level)
                .Take(top)
                .Select(s =>
                {
                    string txt = Strip(s.def.LabelCap) + " " + (s.TotallyDisabled ? "-" : s.Level.ToString());
                    if (s.passion != Passion.None && !s.TotallyDisabled) txt += " (" + s.passion.ToString().ToLowerInvariant() + " passion)";
                    return txt;
                });
            return StrArray(list);
        }

        // Enabled work types with their priority, e.g. {"Cooking":1,"Hauling":3}.
        public static JsonValue Work(Pawn p)
        {
            if (p.workSettings == null || !p.workSettings.EverWork) return null;
            var o = JsonValue.NewObject();
            foreach (var w in VisibleWorkTypes())
            {
                if (p.WorkTypeIsDisabled(w)) continue;
                int v = RawPriority(p, w);
                if (v > 0) o.Set(WorkLabel(w), v);
            }
            return o;
        }

        // Mood thoughts, most negative first.
        public static JsonValue Thoughts(Pawn p, int n)
        {
            var th = p.needs?.mood?.thoughts;
            if (th == null) return null;
            var groups = new List<Thought>();
            th.GetDistinctMoodThoughtGroups(groups);
            var list = groups
                .Select(g => new { g, off = th.MoodOffsetOfGroup(g) })
                .Where(x => x.off <= -0.5f)
                .OrderBy(x => x.off)
                .Take(n)
                .Select(x => Strip(x.g.LabelCap) + " " + (x.off > 0 ? "+" : "") + Math.Round(x.off));
            return StrArray(list);
        }

        public static JsonValue Hediffs(Pawn p, int max)
        {
            var hs = p.health?.hediffSet;
            if (hs == null) return null;
            var items = new List<(int prio, string text)>();
            foreach (var h in hs.hediffs)
            {
                if (h == null || !h.Visible || !h.def.isBad) continue;
                string txt = Strip(h.LabelCap);
                if (h.Part != null) txt += " (" + Strip(h.Part.Label) + ")";
                int prio = 3;
                if (h.Bleeding) { txt += ", bleeding"; prio = 0; }
                bool needsTend = false;
                try { needsTend = h.TendableNow() && !h.IsTended(); } catch { }
                if (needsTend) { txt += ", needs tending"; prio = Math.Min(prio, 1); }
                if (h.def.lethalSeverity > 0f) prio = Math.Min(prio, 1);
                if (h.IsPermanent()) { txt += ", permanent"; prio = Math.Max(prio, 4); }
                items.Add((prio, txt));
            }
            if (items.Count == 0) return null;
            var res = items.OrderBy(x => x.prio).Take(max).Select(x => x.text).ToList();
            if (items.Count > max) res.Add("+" + (items.Count - max) + " more");
            return StrArray(res);
        }

        public static JsonValue LowNeeds(Pawn p)
        {
            if (p.needs == null) return null;
            var res = new List<string>();
            foreach (var n in p.needs.AllNeeds)
            {
                if (n == null || n is Need_Mood) continue;
                bool show = true;
                try { show = n.ShowOnNeedList; } catch { }
                if (!show) continue;
                if (n.CurLevelPercentage < 0.3f) res.Add(Strip(n.LabelCap) + " " + Pct(n.CurLevelPercentage) + "%");
            }
            return res.Count == 0 ? null : StrArray(res);
        }

        public static string BreakRisk(Pawn p)
        {
            if (p.InMentalState) return "in mental break: " + Strip(p.MentalStateDef?.label ?? "?");
            var mb = p.mindState?.mentalBreaker;
            if (mb == null || p.needs?.mood == null) return null;
            if (mb.BreakExtremeIsImminent) return "extreme break imminent";
            if (mb.BreakMajorIsImminent) return "major break imminent";
            if (mb.BreakMinorIsImminent) return "minor break imminent";
            return "ok (" + Pct(mb.CurMood - mb.BreakThresholdMinor) + "% above minor break threshold)";
        }

        public static JsonValue Equipment(Pawn p)
        {
            var o = JsonValue.NewObject();
            var ce = Rimling.Core.Compat.CombatExtendedAdapter.State(p); if (ce != null) o["combat_extended"] = ce;
            if (p.equipment?.Primary != null) o.Set("weapon", Strip(p.equipment.Primary.LabelCap));
            if (p.apparel != null && p.apparel.WornApparel.Count > 0)
                o["apparel"] = StrArray(p.apparel.WornApparel.Take(8).Select(a => Strip(a.LabelCap)));
            return o.Count == 0 ? null : o;
        }
    }
}
