using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using RimWorld;
using UnityEngine;
using Verse;
using Rimling.Core;

namespace Rimling.Tools.Cheats
{
    // Shared helpers for the Cheats tool set (ported/cleaned up from Majestas' CapabilityRegistry).
    // Nothing here talks to other Rimling modules directly — only Core + vanilla RimWorld APIs.
    public static class CheatCommon
    {
        public static T Def<T>(string name) where T : Def
            => string.IsNullOrEmpty(name) ? null : DefDatabase<T>.GetNamedSilentFail(name);

        public static bool Match(string filter, string s)
            => string.IsNullOrEmpty(filter) || (s != null && s.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);

        public static Passion ParsePassion(string v)
        {
            v = (v ?? "").Trim().ToLowerInvariant();
            if (v == "major" || v == "2") return Passion.Major;
            if (v == "minor" || v == "1") return Passion.Minor;
            return Passion.None;
        }

        public static bool TryParseQuality(string v, out QualityCategory q)
            => Enum.TryParse(v, true, out q);

        public static string Trunc(string s, int n) => string.IsNullOrEmpty(s) || s.Length <= n ? s : s.Substring(0, n) + "…";

        // A brief neutral in-game note (NOT a letter). Used sparingly, only where the change is
        // otherwise invisible to the player (weather/factor/goodwill/research/pact price).
        public static void Note(TaggedString text)
        {
            try { Messages.Message(text, MessageTypeDefOf.NeutralEvent, historical: false); } catch { }
        }

        public static Faction FindFaction(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var fdef = DefDatabase<FactionDef>.GetNamedSilentFail(name);
            if (fdef != null)
            {
                var f = Find.FactionManager.FirstFactionOfDef(fdef);
                if (f != null) return f;
            }
            return Find.FactionManager.AllFactions.FirstOrDefault(f => f.Name == name || (f.def != null && f.def.defName == name));
        }

        public static void HealFully(Pawn p)
        {
            if (p?.health?.hediffSet == null) return;
            var hs = p.health.hediffSet;
            for (int i = hs.hediffs.Count - 1; i >= 0; i--)
            {
                var h = hs.hediffs[i];
                if (h is Hediff_Injury || h is Hediff_MissingPart || h is Hediff_Addiction
                    || (h.def != null && (h.def.tendable || h.def.makesSickThought || h.def.chronic)))
                {
                    try { p.health.RemoveHediff(h); } catch { }
                }
            }
            try { p.health.Notify_HediffChanged(null); } catch { }
        }

        // "Targetless dev-tool" style group selection (colonists/prisoners/slaves/enemies/...).
        public static List<Pawn> GetGroup(Map map, string group)
        {
            var res = new List<Pawn>();
            if (map == null || string.IsNullOrEmpty(group)) return res;
            group = group.Trim().ToLowerInvariant();
            foreach (var p in map.mapPawns.AllPawnsSpawned)
            {
                if (p == null || p.Dead) continue;
                bool hit = false;
                switch (group)
                {
                    case "colonists": hit = p.IsColonist && p.Faction == Faction.OfPlayer; break;
                    case "prisoners": hit = p.IsPrisonerOfColony; break;
                    case "slaves": hit = p.IsSlaveOfColony; break;
                    case "enemies":
                    case "raiders": hit = p.HostileTo(Faction.OfPlayer); break;
                    case "downed_enemies": hit = p.HostileTo(Faction.OfPlayer) && p.Downed; break;
                    case "wild_animals": hit = p.RaceProps != null && p.RaceProps.Animal && p.Faction == null; break;
                    case "all_humans": hit = p.RaceProps != null && p.RaceProps.Humanlike; break;
                }
                if (hit) res.Add(p);
            }
            return res;
        }

        // Difficulty factor reflection (research/yield/threat/mood sliders etc.). Shared by set_factor
        // and by list_defs' "factor" category.
        public static FieldInfo FactorField(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            return typeof(Difficulty).GetField(name, BindingFlags.Instance | BindingFlags.Public);
        }

        public static object GetFactorValue(FieldInfo fi)
        {
            var diff = Find.Storyteller?.difficulty;
            return diff == null || fi == null ? null : fi.GetValue(diff);
        }
    }

    // The FIX for Majestas' worst footgun: never silently act on "the first colonist" when a name is
    // missing or doesn't match. Every lookup either returns exactly one pawn, or a friendly, localized
    // error that lists concrete candidates so the model (and the player, if it relays the message) can
    // retry with a real name.
    public static class PawnResolver
    {
        public static Pawn Resolve(Map map, JsonValue args, out string error, string idKey = "pawn_id", string nameKey = "pawn", Func<Pawn, bool> filter = null)
        {
            error = null;
            var pool = Pool(map, filter);

            bool hasId = args != null && args.Has(idKey);
            string name = args != null ? args.GetString(nameKey, "") : "";

            if (hasId)
            {
                int id = args.GetInt(idKey, -1);
                var byId = pool.FirstOrDefault(p => p.thingIDNumber == id);
                if (byId == null)
                {
                    // widen the search (caravans, cryptosleep, world pawns) before giving up
                    try { byId = WidePool(filter).FirstOrDefault(p => p.thingIDNumber == id); } catch { }
                }
                if (byId != null) return byId;
                error = "Rimling.Cheats.Error.PawnIdNotFound".Translate().Formatted(id);
                return null;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                error = "Rimling.Cheats.Error.PawnNameRequired".Translate().Formatted(CandidatesText(pool));
                return null;
            }

            string q = name.Trim();
            var exact = pool.Where(p => NameMatches(p, q, exactOnly: true)).ToList();
            if (exact.Count == 1) return exact[0];
            if (exact.Count > 1)
            {
                error = "Rimling.Cheats.Error.PawnAmbiguous".Translate().Formatted(q, CandidatesText(exact));
                return null;
            }

            var fuzzy = pool.Where(p => NameMatches(p, q, exactOnly: false)).ToList();
            if (fuzzy.Count == 1) return fuzzy[0];
            if (fuzzy.Count > 1)
            {
                error = "Rimling.Cheats.Error.PawnAmbiguous".Translate().Formatted(q, CandidatesText(fuzzy));
                return null;
            }

            error = "Rimling.Cheats.Error.PawnNotFound".Translate().Formatted(q, CandidatesText(pool));
            return null;
        }

        static bool NameMatches(Pawn p, string query, bool exactOnly)
        {
            if (p == null) return false;
            string ls = p.LabelShort ?? "";
            string fn = "";
            try { fn = p.Name != null ? p.Name.ToStringShort : ""; } catch { }
            if (exactOnly)
                return string.Equals(ls, query, StringComparison.OrdinalIgnoreCase) || (fn.Length > 0 && string.Equals(fn, query, StringComparison.OrdinalIgnoreCase));
            return ls.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || (fn.Length > 0 && fn.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        static List<Pawn> Pool(Map map, Func<Pawn, bool> filter)
        {
            var res = new List<Pawn>();
            try { if (map != null) res.AddRange(map.mapPawns.AllPawnsSpawned); } catch { }
            if (filter != null) res = res.Where(filter).ToList();
            return res;
        }

        static List<Pawn> WidePool(Func<Pawn, bool> filter)
        {
            List<Pawn> res;
            try { res = PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead.ToList(); } catch { res = new List<Pawn>(); }
            if (filter != null) res = res.Where(filter).ToList();
            return res;
        }

        public static string CandidatesText(IEnumerable<Pawn> pool, int max = 8)
        {
            var names = pool.Where(p => p != null).Select(p => p.LabelShort).Where(s => !string.IsNullOrEmpty(s)).Distinct().Take(max).ToList();
            if (names.Count == 0) return "Rimling.Cheats.Error.NoColonistsHere".Translate();
            return string.Join(", ", names);
        }

        // "random|all|worst|<name>" style target selection used by inflict/bless-style tools.
        // Same fix applies: an unmatched name is an error, never a silent random fallback.
        public static List<Pawn> SelectTargets(Map map, string mode, out string error, Func<Pawn, bool> filter = null)
        {
            error = null;
            var pool = Pool(map, filter ?? (p => p.IsColonist && p.Faction == Faction.OfPlayer));
            if (pool.Count == 0) { error = "Rimling.Cheats.Error.NoColonistsHere".Translate(); return new List<Pawn>(); }
            mode = (mode ?? "random").Trim();
            string ml = mode.ToLowerInvariant();
            if (ml == "all") return pool;
            if (ml == "worst") return new List<Pawn> { pool.OrderBy(p => p.health.summaryHealth.SummaryHealthPercent).First() };
            if (ml == "random" || ml.Length == 0) return new List<Pawn> { pool.RandomElement() };

            var exact = pool.Where(p => NameMatches(p, mode, exactOnly: true)).ToList();
            if (exact.Count == 1) return exact;
            if (exact.Count > 1) { error = "Rimling.Cheats.Error.PawnAmbiguous".Translate().Formatted(mode, CandidatesText(exact)); return new List<Pawn>(); }
            var fuzzy = pool.Where(p => NameMatches(p, mode, exactOnly: false)).ToList();
            if (fuzzy.Count == 1) return fuzzy;
            if (fuzzy.Count > 1) { error = "Rimling.Cheats.Error.PawnAmbiguous".Translate().Formatted(mode, CandidatesText(fuzzy)); return new List<Pawn>(); }
            error = "Rimling.Cheats.Error.PawnNotFound".Translate().Formatted(mode, CandidatesText(pool));
            return new List<Pawn>();
        }
    }
}
