using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    // A trait with a specific degree (e.g. NaturalMood +2 = "sanguine").
    internal struct TraitPick
    {
        public TraitDef Def;
        public int Degree;
        public bool AnyDegree;     // for removal: match the trait whatever its degree
        // Never calls TraitDef.DataAtDegree with an unknown degree (that logs an error).
        public string Label
        {
            get
            {
                if (Def == null) return "?";
                if (Def.degreeDatas != null) foreach (var d in Def.degreeDatas) if (d.degree == Degree) return d.label;
                return Def.label ?? Def.defName;
            }
        }
        public string Id => Def == null ? "?" : Def.defName + (Def.degreeDatas != null && Def.degreeDatas.Count > 1 ? ":" + Degree : "");
    }

    // Forgiving lookups for things players and models say ("optimist", "Shooting", "major", "farm kid").
    internal static class Lookup
    {
        sealed class TraitOption { public TraitDef Def; public TraitDegreeData Data; }

        // Accepts "Tough", "tough", "Optimist", "NaturalMood:2", "NaturalMood 2" or {trait, degree}.
        public static bool Trait(JsonValue item, out TraitPick pick, out string error)
        {
            pick = default; error = null;
            if (item == null || item.IsNull) { error = "Missing trait."; return false; }
            string q; int? deg = null;
            if (item.IsObject)
            {
                q = item.GetString("trait") ?? item.GetString("def") ?? item.GetString("name");
                if (Kit.TryInt(item, "degree", out var d)) deg = d;
            }
            else q = item.AsString();
            if (string.IsNullOrWhiteSpace(q)) { error = "Missing trait."; return false; }
            q = q.Trim();
            int sep = q.LastIndexOfAny(new[] { ':', ' ' });
            if (!deg.HasValue && sep > 0 && int.TryParse(q.Substring(sep + 1), out var sd)) { deg = sd; q = q.Substring(0, sep).Trim(); }

            var opts = new List<TraitOption>();
            foreach (var td in DefDatabase<TraitDef>.AllDefsListForReading)
                if (td.degreeDatas != null) foreach (var dd in td.degreeDatas) opts.Add(new TraitOption { Def = td, Data = dd });

            if (deg.HasValue)
            {
                var defs = opts.Where(o => o.Data.degree == deg.Value).ToList();
                var hit = Kit.Find(defs, q, o => new[] { o.Def.defName, o.Def.label, o.Data.label, o.Data.labelMale, o.Data.labelFemale }, o => o.Def.defName + ":" + o.Data.degree + " (" + o.Data.label + ")", "trait", out error);
                if (hit == null) return false;
                pick = new TraitPick { Def = hit.Def, Degree = hit.Data.degree };
                return true;
            }
            // Degree labels first ("optimist"), then defName for single-degree traits ("Tough").
            var found = Kit.Find(opts, q, o => new[] { o.Data.label, o.Data.labelMale, o.Data.labelFemale, o.Def.degreeDatas.Count == 1 ? o.Def.defName : null, o.Def.degreeDatas.Count == 1 ? o.Def.label : null },
                                 o => o.Def.defName + (o.Def.degreeDatas.Count > 1 ? ":" + o.Data.degree : "") + " (" + o.Data.label + ")", "trait", out var err1);
            if (found != null) { pick = new TraitPick { Def = found.Def, Degree = found.Data.degree }; return true; }
            var multi = DefDatabase<TraitDef>.AllDefsListForReading.FirstOrDefault(t => t.degreeDatas != null && t.degreeDatas.Count > 1 && (string.Equals(t.defName, q, StringComparison.OrdinalIgnoreCase) || Kit.Norm(t.label) == Kit.Norm(q)));
            if (multi != null)
            {
                error = "Trait '" + multi.defName + "' has several degrees; pick one: " + Kit.Join(multi.degreeDatas.Select(d => multi.defName + ":" + d.degree + " (" + d.label + ")")) + ".";
                return false;
            }
            error = err1;
            return false;
        }

        public static SkillDef Skill(string q, out string error) =>
            Kit.Find(DefDatabase<SkillDef>.AllDefsListForReading, q, s => new[] { s.defName, s.label, s.skillLabel }, s => s.defName, "skill", out error);

        public static bool Passion(JsonValue v, out Passion passion, out string error)
        {
            passion = RimWorld.Passion.None; error = null;
            string s = (v?.AsString() ?? "").Trim().ToLowerInvariant();
            switch (s)
            {
                case "": case "none": case "0": case "no": case "false": passion = RimWorld.Passion.None; return true;
                case "minor": case "1": case "interested": case "small": case "low": passion = RimWorld.Passion.Minor; return true;
                case "major": case "2": case "burning": case "big": case "high": passion = RimWorld.Passion.Major; return true;
            }
            error = "Passion must be none, minor or major (got '" + s + "').";
            return false;
        }

        public static BackstoryDef Backstory(string q, BackstorySlot slot, out string error)
        {
            var pool = DefDatabase<BackstoryDef>.AllDefsListForReading.Where(b => b.slot == slot);
            return Kit.Find(pool, q, b => new[] { b.defName, b.identifier, b.title, b.titleFemale, b.titleShort, b.titleShortFemale },
                            b => b.defName + " (" + b.title + ")", slot == BackstorySlot.Childhood ? "childhood backstory" : "adulthood backstory", out error);
        }

        public static bool Quality(string q, out QualityCategory quality)
        {
            quality = QualityCategory.Normal;
            if (string.IsNullOrWhiteSpace(q)) return false;
            foreach (QualityCategory c in Enum.GetValues(typeof(QualityCategory)))
            {
                string lbl = null;
                try { lbl = c.GetLabel(); } catch { }
                if (string.Equals(c.ToString(), q.Trim(), StringComparison.OrdinalIgnoreCase) || (lbl != null && string.Equals(lbl, q.Trim(), StringComparison.OrdinalIgnoreCase))) { quality = c; return true; }
            }
            return false;
        }

        // Who a scenario pawn modifier applies to. Default for the player's intentions: their own colonists.
        public static bool Context(string q, out PawnGenerationContext ctx)
        {
            ctx = PawnGenerationContext.PlayerStarter;
            switch (Kit.Norm(q))
            {
                case "": case "startingcolonists": case "colonists": case "playerstarter": case "starting": case "player": ctx = PawnGenerationContext.PlayerStarter; return true;
                case "all": case "everyone": case "allpawns": ctx = PawnGenerationContext.All; return true;
                case "nonplayer": case "others": case "otherpawns": ctx = PawnGenerationContext.NonPlayer; return true;
            }
            return false;
        }

        // Stuff for a stuffable thing; null query = the vanilla default stuff.
        public static ThingDef Stuff(ThingDef thing, string q, out string error)
        {
            error = null;
            if (thing == null || !thing.MadeFromStuff) return null;
            var allowed = GenStuff.AllowedStuffsFor(thing).ToList();
            if (string.IsNullOrWhiteSpace(q)) return GenStuff.DefaultStuffFor(thing) ?? allowed.FirstOrDefault();
            return Kit.Find(allowed, q, d => new[] { d.defName, d.label }, d => d.defName, "material for " + thing.label, out error);
        }

        // ThingDefs a scenario may give as starting items (same filter as ScenPart_ThingCount.PossibleThingDefs).
        public static bool IsStartingThing(ThingDef d) =>
            d != null && ((d.category == ThingCategory.Item && d.scatterableOnMapGen && !d.destroyOnDrop) || (d.category == ThingCategory.Building && d.Minifiable));
    }
}
