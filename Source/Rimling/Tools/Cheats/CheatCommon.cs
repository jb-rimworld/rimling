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

        // Like Def<T>, but also accepts the in-game label or a different letter case ("microelectronics basics",
        // "silver") when exactly one def matches. Never guesses between several.
        public static T DefOrLabel<T>(string name) where T : Def
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var d = Def<T>(name);
            if (d != null) return d;
            string q = name.Trim();
            d = Def<T>(q);
            if (d != null) return d;
            T hit = null;
            foreach (var x in DefDatabase<T>.AllDefsListForReading)
            {
                if (x == null) continue;
                if (string.Equals(x.defName, q, StringComparison.OrdinalIgnoreCase) || string.Equals(x.label, q, StringComparison.OrdinalIgnoreCase))
                {
                    if (hit != null && hit != x) return null;   // ambiguous
                    hit = x;
                }
            }
            return hit;
        }

        // Up to max defNames (with labels) that look like what the model meant, for "not found" errors.
        public static string Suggest<T>(string query, Func<T, bool> filter = null, int max = 6) where T : Def
        {
            if (string.IsNullOrWhiteSpace(query)) return "";
            string q = query.Trim();
            string q3 = q.Length > 3 ? q.Substring(0, 3) : q;
            var all = DefDatabase<T>.AllDefsListForReading.Where(d => d != null && (filter == null || filter(d)));
            var hits = all.Where(d => Match(q, d.defName) || Match(q, d.label) || (d.label != null && q.IndexOf(d.label, StringComparison.OrdinalIgnoreCase) >= 0 && d.label.Length >= 4)).Take(max).ToList();
            if (hits.Count == 0) hits = all.Where(d => d.defName.StartsWith(q3, StringComparison.OrdinalIgnoreCase) || (d.label != null && d.label.StartsWith(q3, StringComparison.OrdinalIgnoreCase))).Take(max).ToList();
            return string.Join(", ", hits.Select(d => string.IsNullOrEmpty(d.label) ? d.defName : d.defName + " (" + d.label + ")"));
        }

        public static string NotFound(string what, string name, string suggestions, string listCategory)
        {
            string s = "No such " + what + ": '" + (name ?? "") + "'.";
            if (!string.IsNullOrEmpty(suggestions)) s += " Did you mean: " + suggestions + "?";
            if (!string.IsNullOrEmpty(listCategory)) s += " (use list_defs " + listCategory + ")";
            return s;
        }

        // Player-facing name of a def: its in-game label, or the defName when it has none.
        public static string LabelOf(Def d) => d == null ? "?" : (string.IsNullOrEmpty(d.label) ? d.defName : d.label);
        public static string LabelCapOf(Def d) => d == null ? "?" : LabelOf(d).CapitalizeFirst();

        // Label for a def name as sent by the model (falls back to the raw text when it doesn't resolve).
        public static string LabelFor<T>(string name) where T : Def
        {
            var d = DefOrLabel<T>(name);
            if (d != null) return LabelOf(d);
            return string.IsNullOrEmpty(name) ? "?" : name;
        }

        // Translated word for an enum-like argument (group, action, mode, target …): key prefix + value.
        // Values without a key stay as sent.
        public static string Word(string keyPrefix, string value)
        {
            if (string.IsNullOrEmpty(value)) return "?";
            string key = keyPrefix + value.Trim().ToLowerInvariant();
            try { if (key.CanTranslate()) return key.Translate().ToString(); } catch { }
            return value;
        }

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
            RestoreMissingParts(p);
            var hs = p.health.hediffSet;
            for (int i = hs.hediffs.Count - 1; i >= 0; i--)
            {
                if (i >= hs.hediffs.Count) continue;
                var h = hs.hediffs[i];
                if (h == null || h is Hediff_MissingPart || h is Hediff_AddedPart) continue;   // parts: see RestoreMissingParts
                if (h is Hediff_Injury || h is Hediff_Addiction
                    || (h.def != null && (h.def.tendable || h.def.makesSickThought || h.def.chronic)))
                {
                    try { p.health.RemoveHediff(h); } catch { }
                }
            }
            try { p.health.Notify_HediffChanged(null); } catch { }
        }

        // Regrows lost natural body parts the way vanilla does (HealthUtility.FindBiggestMissingBodyPart): only the
        // top-most missing parts, and never a part under a prosthetic/bionic (those "missing" children belong to the
        // implant). RestorePart also clears everything below the restored part. Returns how many parts came back.
        public static int RestoreMissingParts(Pawn p)
        {
            if (p?.health?.hediffSet == null) return 0;
            var hs = p.health.hediffSet;
            int n = 0;
            List<Hediff_MissingPart> missing;
            try { missing = hs.GetMissingPartsCommonAncestors().ToList(); } catch { return 0; }
            foreach (var mp in missing)
            {
                try
                {
                    var part = mp?.Part;
                    if (part == null) { if (mp != null && hs.hediffs.Contains(mp)) p.health.RemoveHediff(mp); continue; }   // broken entry
                    if (hs.PartOrAnyAncestorHasDirectlyAddedParts(part)) continue;
                    if (!hs.hediffs.Contains(mp)) continue;
                    p.health.RestorePart(part, null, checkStateChange: false);
                    n++;
                }
                catch (Exception e) { RLog.Exception("restore part", e); }
            }
            if (n > 0) { try { hs.DirtyCache(); } catch { } }
            return n;
        }

        // Adds a hediff the way the game would give it: part-bound conditions land on a fitting body part (from the
        // game's own hediff givers, e.g. cataract -> eye, carcinoma -> any living part), injuries on a random outer
        // part, implants/prosthetics on their install part; everything else on the whole body. Refuses missing-part
        // hediffs (Hediff_MissingPart needs a part and would throw). severity <= 0 keeps the def's default.
        // Returns the added hediffs, or null plus a reason.
        public static List<Hediff> TryAddHediff(Pawn p, HediffDef hd, float severity, out string error)
        {
            error = null;
            if (p?.health?.hediffSet == null || hd == null) { error = "This pawn has no health to change."; return null; }
            var hs = p.health.hediffSet;
            var cls = hd.hediffClass ?? typeof(Hediff);
            var added = new List<Hediff>();

            if (typeof(Hediff_MissingPart).IsAssignableFrom(cls))
            {
                error = hd.defName + " removes a body part; Rimling can't do that with this tool.";
                return null;
            }

            if (typeof(Hediff_Implant).IsAssignableFrom(cls) || DefaultInstallPart(hd) != null)
            {
                if (DefaultInstallPart(hd) == null) { error = hd.defName + " is an implant without a fixed body part; it has to be installed by surgery."; return null; }
                var part = hs.GetNotMissingParts().Where(x => x.def == DefaultInstallPart(hd) && !hs.HasHediff(hd, x)).RandomElementWithFallback();
                if (part == null) { error = p.LabelShort + " has no free " + DefaultInstallPart(hd).label + " for " + hd.label + "."; return null; }
                var h = HediffMaker.MakeHediff(hd, p, part);
                if (severity > 0f) h.Severity = severity;
                p.health.AddHediff(h, part);
                added.Add(h);
                return added;
            }

            if (hd.injuryProps != null || typeof(Hediff_Injury).IsAssignableFrom(cls))
            {
                var part = hs.GetRandomNotMissingPart(DamageDefOf.Cut, BodyPartHeight.Undefined, BodyPartDepth.Outside)
                           ?? hs.GetRandomNotMissingPart(DamageDefOf.Cut);
                if (part == null) { error = p.LabelShort + " has no body part left to hurt."; return null; }
                var h = HediffMaker.MakeHediff(hd, p, part);
                if (severity > 0f) h.Severity = severity;
                p.health.AddHediff(h, part);
                added.Add(h);
                return added;
            }

            if (GiverParts(hd, out var parts, out var anyLivePart))
            {
                if (!HediffGiverUtility.TryApply(p, hd, parts, anyLivePart, 1, added))
                {
                    error = p.LabelShort + " has no body part left that " + hd.label + " could affect (or already has it there).";
                    return null;
                }
                if (severity > 0f) foreach (var h in added) { try { h.Severity = severity; } catch { } }
                return added;
            }

            var wb = HediffMaker.MakeHediff(hd, p);
            if (severity > 0f) wb.Severity = severity;
            p.health.AddHediff(wb);
            added.Add(wb);
            return added;
        }

        // Which body parts the game itself gives a hediff to (hediff giver sets, hediff stages, drug addiction events).
        static Dictionary<HediffDef, (List<BodyPartDef> parts, bool anyLive)> giverParts;

        static bool GiverParts(HediffDef hd, out List<BodyPartDef> parts, out bool anyLivePart)
        {
            parts = null; anyLivePart = false;
            if (giverParts == null)
            {
                var map = new Dictionary<HediffDef, (List<BodyPartDef> parts, bool anyLive)>();
                void Take(HediffGiver g)
                {
                    if (g?.hediff == null) return;
                    bool hasParts = g.partsToAffect != null && g.partsToAffect.Count > 0;
                    if (!hasParts && !g.canAffectAnyLivePart) return;
                    map.TryGetValue(g.hediff, out var cur);
                    if (!hasParts) { map[g.hediff] = (null, true); return; }       // broadest wins: any living part
                    if (cur.anyLive && cur.parts == null) return;
                    var list = cur.parts != null ? new List<BodyPartDef>(cur.parts) : new List<BodyPartDef>();
                    foreach (var bp in g.partsToAffect) if (bp != null && !list.Contains(bp)) list.Add(bp);
                    map[g.hediff] = (list, cur.anyLive || g.canAffectAnyLivePart);
                }
                try
                {
                    foreach (var set in DefDatabase<HediffGiverSetDef>.AllDefsListForReading)
                        if (set?.hediffGivers != null) foreach (var g in set.hediffGivers) Take(g);
                    foreach (var h in DefDatabase<HediffDef>.AllDefsListForReading)
                        if (h?.stages != null) foreach (var st in h.stages) if (st?.hediffGivers != null) foreach (var g in st.hediffGivers) Take(g);
                    foreach (var c in DefDatabase<ChemicalDef>.AllDefsListForReading)
                        if (c?.onGeneratedAddictedEvents != null) foreach (var g in c.onGeneratedAddictedEvents) Take(g);
                }
                catch (Exception e) { RLog.Exception("hediff giver parts", e); }
                giverParts = map;
            }
            if (!giverParts.TryGetValue(hd, out var v)) return false;
            parts = v.parts; anyLivePart = v.anyLive;
            return true;
        }

        // Hediffs that can safely go on the whole body (for list_defs disease): no injury, no missing part, no implant,
        // or the game knows where they belong (TryAddHediff then picks the part).
#if RW15_OR_NEWER
        static BodyPartDef DefaultInstallPart(HediffDef hd) => hd.defaultInstallPart;
#else
        static BodyPartDef DefaultInstallPart(HediffDef hd) => null;   // HediffDef.defaultInstallPart came with 1.5
#endif

        public static bool CanInflictAsCondition(HediffDef hd)
        {
            if (hd == null || hd.injuryProps != null || DefaultInstallPart(hd) != null) return false;
            var cls = hd.hediffClass ?? typeof(Hediff);
            if (typeof(Hediff_Injury).IsAssignableFrom(cls) || typeof(Hediff_MissingPart).IsAssignableFrom(cls) || typeof(Hediff_Implant).IsAssignableFrom(cls)) return false;
            return true;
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

        // The game's own name for a difficulty setting ("Difficulty_<Field>_Label", as on the storyteller page);
        // falls back to the field name split into words.
        public static string FactorLabel(string field)
        {
            if (string.IsNullOrEmpty(field)) return "?";
            try
            {
                string key = "Difficulty_" + field.CapitalizeFirst() + "_Label";
                if (key.CanTranslate()) return key.Translate().ToString();
            }
            catch { }
            var sb = new StringBuilder();
            foreach (char c in field)
            {
                if (char.IsUpper(c) && sb.Length > 0) sb.Append(' ');
                sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        public static string FactorValueText(object v)
        {
            if (v is bool b) return (b ? "Rimling.Cheats.Word.On" : "Rimling.Cheats.Word.Off").Translate().ToString();
            if (v is float f) return f.ToString("0.##");
            if (v is double d) return d.ToString("0.##");
            return v?.ToString() ?? "?";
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
