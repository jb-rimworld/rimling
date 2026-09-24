using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;
using Rimling.Core;

namespace Rimling.Tools.Cheats
{
    // Cheat-tier tools that operate on one named/identified pawn: edit_pawn, heal, inspire.
    [RimlingToolProvider]
    public static class PawnToolsProvider
    {
        public static void Register()
        {
            RegisterEditPawn();
            RegisterHeal();
            RegisterInspire();
        }

        // ---------------- edit_pawn ----------------
        static void RegisterEditPawn()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "edit_pawn",
                Category = "cheat",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Edit one pawn directly (Character-Editor-style; no other mod needed). Identify the pawn with 'pawn' (exact or partial name, case-insensitive; must be unambiguous) " +
                              "or 'pawn_id' (a thingIDNumber you got from a previous tool result). Optional: skills{SkillDefName:0-20}, passions{SkillDefName:'major'|'minor'|'none'}, " +
                              "add_traits[TraitDefName], remove_traits[TraitDefName] (see list_defs trait; traits that come from genes can't be removed), heal(bool), remove_bad_hediffs(bool), " +
                              "add_hediff(HediffDefName; anything harmful — diseases, injuries, bad conditions — needs the Destructive permission), age(years), " +
                              "give_weapon(ThingDefName of a primary weapon), give_apparel[ThingDefName], give_inventory[{defName,count}]. Replaced weapons/clothes are dropped at the pawn's feet " +
                              "(or put in their inventory when they're away), never deleted. Skills/passions/traits/age can be undone; health and gear cannot.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                    "\"pawn\":{\"type\":\"string\"},\"pawn_id\":{\"type\":\"integer\"}," +
                    "\"skills\":{\"type\":\"object\"},\"passions\":{\"type\":\"object\"}," +
                    "\"add_traits\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"remove_traits\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}," +
                    "\"heal\":{\"type\":\"boolean\"},\"remove_bad_hediffs\":{\"type\":\"boolean\"},\"add_hediff\":{\"type\":\"string\"},\"age\":{\"type\":\"number\"}," +
                    "\"give_weapon\":{\"type\":\"string\"},\"give_apparel\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}," +
                    "\"give_inventory\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"defName\":{\"type\":\"string\"},\"count\":{\"type\":\"integer\"}}}}" +
                    "},\"required\":[]}",
                Preview = (ctx, a) =>
                {
                    var p = PawnResolver.Resolve(ctx.Map, a, out var err);
                    string who = p != null ? p.LabelShort : (a.GetString("pawn", "") ?? "?");
                    return "Rimling.Cheats.Preview.EditPawn".Translate().Formatted(who, DescribeEditArgs(a));
                },
                Execute = (ctx, a) =>
                {
                    var p = PawnResolver.Resolve(ctx.Map, a, out var err);
                    if (p == null) return ToolResult.Fail("not_found", err);
                    string who = p.LabelShort;

                    // Checked before anything changes, so a refused call never leaves a half-edited pawn.
                    HediffDef addHediff = null;
                    var addH = a.GetString("add_hediff", null);
                    if (!string.IsNullOrEmpty(addH))
                    {
                        addHediff = CheatCommon.DefOrLabel<HediffDef>(addH);
                        if (addHediff == null) return ToolResult.Fail("not_found", CheatCommon.NotFound("HediffDef", addH, CheatCommon.Suggest<HediffDef>(addH), "disease"));
                        if (CheatSafety.IsHarmfulHediff(addHediff) && !ToolRegistry.TierAllowed(ToolTier.Destructive, out var why))
                            return ToolResult.Fail("forbidden", addHediff.defName + " harms the pawn. " + why);
                    }

                    var ch = new List<string>();      // player-facing change lines (translated)
                    var notes = new List<string>();   // things that were skipped, for the model
                    var undoSkills = new Dictionary<SkillDef, (int level, Passion passion, float xp)>();
                    var undoTraitsAdded = new List<TraitDef>();
                    var undoTraitsRemoved = new List<Trait>();
                    long? undoAge = null;

                    try
                    {
                        var skills = a["skills"];
                        if (skills != null && skills.IsObject && p.skills != null)
                            foreach (var kv in skills.Obj)
                            {
                                var sd = CheatCommon.DefOrLabel<SkillDef>(kv.Key); if (sd == null) { notes.Add("unknown skill " + kv.Key); continue; }
                                var rec = p.skills.GetSkill(sd); if (rec == null) continue;
                                if (!undoSkills.ContainsKey(sd)) undoSkills[sd] = (rec.Level, rec.passion, rec.xpSinceLastLevel);
                                rec.Level = Mathf.Clamp(kv.Value.AsInt(rec.Level), 0, 20);
                                rec.xpSinceLastLevel = 0f;   // stored XP would otherwise push a lowered skill straight back up
                                ch.Add("Rimling.Cheats.Change.Skill".Translate().Formatted(who, CheatCommon.LabelOf(sd), rec.Level).ToString());
                            }
                        var pass = a["passions"];
                        if (pass != null && pass.IsObject && p.skills != null)
                            foreach (var kv in pass.Obj)
                            {
                                var sd = CheatCommon.DefOrLabel<SkillDef>(kv.Key); if (sd == null) { notes.Add("unknown skill " + kv.Key); continue; }
                                var rec = p.skills.GetSkill(sd); if (rec == null) continue;
                                if (!undoSkills.ContainsKey(sd)) undoSkills[sd] = (rec.Level, rec.passion, rec.xpSinceLastLevel);
                                rec.passion = CheatCommon.ParsePassion(kv.Value.AsString());
                                ch.Add("Rimling.Cheats.Change.Passion".Translate().Formatted(who, CheatCommon.LabelOf(sd), PassionWord(rec.passion)).ToString());
                            }
                        var at = a["add_traits"];
                        if (at != null && at.IsArray && p.story?.traits != null)
                            foreach (var tv in at.Arr)
                            {
                                var td = CheatCommon.DefOrLabel<TraitDef>(tv.AsString()); if (td == null) { notes.Add("unknown trait " + tv.AsString()); continue; }
                                if (p.story.traits.HasTrait(td)) continue;
                                int deg = (td.degreeDatas != null && td.degreeDatas.Count > 0) ? td.degreeDatas[0].degree : 0;
                                var trait = new Trait(td, deg, true);
                                p.story.traits.GainTrait(trait);
                                undoTraitsAdded.Add(td);
                                ch.Add("Rimling.Cheats.Change.TraitAdded".Translate().Formatted(who, TraitLabel(trait, td)).ToString());
                            }
                        var rt = a["remove_traits"];
                        if (rt != null && rt.IsArray && p.story?.traits != null)
                            foreach (var tv in rt.Arr)
                            {
                                var td = CheatCommon.DefOrLabel<TraitDef>(tv.AsString()); if (td == null) { notes.Add("unknown trait " + tv.AsString()); continue; }
                                var tr = p.story.traits.GetTrait(td); if (tr == null) continue;
                                // Removing a gene's trait would delete the gene itself (TraitSet.RemoveTrait), which undo can't bring back.
                                if (tr.sourceGene != null) { notes.Add(td.defName + " comes from a gene and was kept"); continue; }
                                p.story.traits.RemoveTrait(tr);
                                undoTraitsRemoved.Add(tr);
                                ch.Add("Rimling.Cheats.Change.TraitRemoved".Translate().Formatted(who, TraitLabel(tr, td)).ToString());
                            }
                        if (a.GetBool("heal")) { CheatCommon.HealFully(p); ch.Add("Rimling.Cheats.Change.Healed".Translate().Formatted(who).ToString()); }
                        if (a.GetBool("remove_bad_hediffs") && p.health != null)
                        {
                            int restored = CheatCommon.RestoreMissingParts(p);
                            var bad = p.health.hediffSet.hediffs.Where(h => h.def != null && h.def.isBad && !(h is Hediff_MissingPart) && !(h is Hediff_AddedPart)).ToList();
                            foreach (var h in bad) { try { p.health.RemoveHediff(h); } catch { } }
                            if (bad.Count + restored > 0) ch.Add("Rimling.Cheats.Change.BadHediffsRemoved".Translate().Formatted(who, bad.Count + restored).ToString());
                        }
                        if (addHediff != null)
                        {
                            var added = CheatCommon.TryAddHediff(p, addHediff, -1f, out var herr);
                            if (added == null) notes.Add(herr);
                            else ch.Add("Rimling.Cheats.Change.HediffAdded".Translate().Formatted(who, CheatCommon.LabelOf(addHediff)).ToString());
                        }
                        if (a.Has("age") && p.ageTracker != null)
                        {
                            undoAge = p.ageTracker.AgeBiologicalTicks;
                            p.ageTracker.AgeBiologicalTicks = (long)(Math.Max(0.0, a.GetDouble("age")) * 3600000.0);
                            ch.Add("Rimling.Cheats.Change.Age".Translate().Formatted(who, p.ageTracker.AgeBiologicalYears).ToString());
                        }

                        var weap = a.GetString("give_weapon", null);
                        if (!string.IsNullOrEmpty(weap) && p.equipment != null)
                        {
                            var def = CheatCommon.DefOrLabel<ThingDef>(weap);
                            if (def == null) notes.Add(CheatCommon.NotFound("weapon", weap, CheatCommon.Suggest<ThingDef>(weap, d => d.IsWeapon), "weapon"));
                            else if (!def.IsWeapon || def.equipmentType != EquipmentType.Primary) notes.Add(def.defName + " is not a weapon a pawn can wield");
                            else
                            {
                                var stuff = def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null;
                                if (ThingMaker.MakeThing(def, stuff) is ThingWithComps thing)
                                {
                                    var old = p.equipment.Primary;
                                    if (old != null)
                                    {
                                        PutAwayWeapon(p, old);
                                        ch.Add("Rimling.Cheats.Change.OldWeapon".Translate().Formatted(who, old.LabelShortCap).ToString());
                                    }
                                    p.equipment.AddEquipment(thing);
                                    ch.Add("Rimling.Cheats.Change.Weapon".Translate().Formatted(who, thing.LabelShortCap).ToString());
                                    var ammo = CECompat.MakeAmmoFor(def);
                                    if (ammo != null && p.inventory != null && p.inventory.innerContainer.TryAdd(ammo))
                                        ch.Add("Rimling.Cheats.Change.Inventory".Translate().Formatted(who, ammo.stackCount + "x " + CheatCommon.LabelOf(ammo.def)).ToString());
                                }
                            }
                        }
                        var ap = a["give_apparel"];
                        if (ap != null && ap.IsArray && p.apparel != null)
                            foreach (var av in ap.Arr)
                            {
                                var def = CheatCommon.DefOrLabel<ThingDef>(av.AsString());
                                if (def == null) { notes.Add(CheatCommon.NotFound("apparel", av.AsString(), CheatCommon.Suggest<ThingDef>(av.AsString(), d => d.IsApparel), "apparel")); continue; }
                                if (!def.IsApparel) { notes.Add(def.defName + " is not clothing"); continue; }
                                var stuff = def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null;
                                if (!(ThingMaker.MakeThing(def, stuff) is Apparel appa)) continue;
                                if (!ApparelUtility.HasPartsToWear(p, def) || !appa.PawnCanWear(p, ignoreGender: true))
                                {
                                    notes.Add(who + " can't wear " + def.defName);
                                    appa.Destroy();
                                    continue;
                                }
                                // Take off whatever it replaces ourselves: Wear() would silently delete it when the pawn isn't on a map.
                                foreach (var worn in p.apparel.WornApparel.ToList())
                                    if (!ApparelUtility.CanWearTogether(def, worn.def, p.RaceProps.body))
                                        PutAwayApparel(p, worn);
                                p.apparel.Wear(appa, dropReplacedApparel: true);
                                if (p.apparel.Wearing(appa)) ch.Add("Rimling.Cheats.Change.Apparel".Translate().Formatted(who, appa.LabelShortCap).ToString());
                                else { notes.Add(who + " couldn't put on " + def.defName); if (!appa.Destroyed && appa.holdingOwner == null && !appa.Spawned) appa.Destroy(); }
                            }
                        var inv = a["give_inventory"];
                        if (inv != null && inv.IsArray && p.inventory != null)
                            foreach (var iv in inv.Arr)
                            {
                                string n = iv.GetString("defName", null);
                                var def = CheatCommon.DefOrLabel<ThingDef>(n);
                                if (def == null) { notes.Add(CheatCommon.NotFound("item", n, CheatCommon.Suggest<ThingDef>(n, ItemsPawnsToolsProvider.IsGivableItem), "item")); continue; }
                                if (!ItemsPawnsToolsProvider.IsGivableItem(def)) { notes.Add(ItemsPawnsToolsProvider.NotAnItem(def)); continue; }
                                bool minify = def.category == ThingCategory.Building;
                                int remaining = Mathf.Clamp(iv.GetInt("count", 1), 1, 100000);
                                int stackMax = minify ? 1 : Math.Max(1, def.stackLimit);
                                int given = 0, guard = 0;
                                while (remaining > 0 && guard++ < 50)
                                {
                                    Thing thing = ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
                                    int c = Math.Min(remaining, stackMax);
                                    thing.stackCount = c;
                                    if (minify) { var packed = thing.MakeMinified(); if (packed == null) { thing.Destroy(); break; } thing = packed; }
                                    if (!p.inventory.innerContainer.TryAdd(thing)) { if (!thing.Destroyed) thing.Destroy(); break; }
                                    remaining -= c; given += c;
                                }
                                if (given > 0) ch.Add("Rimling.Cheats.Change.Inventory".Translate().Formatted(who, given + "x " + CheatCommon.LabelOf(def)).ToString());
                            }
                    }
                    catch (Exception e)
                    {
                        var partial = ToolResult.Fail("failed", "Edited " + p.LabelShort + " partially (" + string.Join("; ", ch) + "); error: " + e.Message);
                        partial.Changes.AddRange(ch);
                        return partial;
                    }

                    string noteText = notes.Count > 0 ? " Skipped: " + string.Join("; ", notes) + "." : "";
                    if (ch.Count == 0) return ToolResult.Success("No changes made to " + p.LabelShort + " (nothing matched)." + noteText);

                    var r = ToolResult.Success("Edited " + p.LabelShort + ": " + string.Join("; ", ch) + "." + noteText);
                    r.Changes.AddRange(ch);

                    if (undoSkills.Count > 0 || undoTraitsAdded.Count > 0 || undoTraitsRemoved.Count > 0 || undoAge.HasValue)
                    {
                        var pawnRef = p;
                        r.WithUndo(() =>
                        {
                            if (pawnRef == null || pawnRef.Destroyed) return;
                            foreach (var kv in undoSkills)
                            {
                                var rec = pawnRef.skills?.GetSkill(kv.Key);
                                if (rec == null) continue;
                                rec.Level = kv.Value.level;
                                rec.passion = kv.Value.passion;
                                rec.xpSinceLastLevel = kv.Value.xp;
                            }
                            if (pawnRef.story?.traits != null)
                            {
                                foreach (var td in undoTraitsAdded)
                                {
                                    var tr = pawnRef.story.traits.GetTrait(td);
                                    if (tr != null && tr.sourceGene == null) pawnRef.story.traits.RemoveTrait(tr);
                                }
                                foreach (var tr in undoTraitsRemoved)
                                    if (!pawnRef.story.traits.HasTrait(tr.def)) pawnRef.story.traits.GainTrait(tr);
                            }
                            if (undoAge.HasValue && pawnRef.ageTracker != null) pawnRef.ageTracker.AgeBiologicalTicks = undoAge.Value;
                        }, "Rimling.Cheats.Undo.EditPawn".Translate().Formatted(p.LabelShort));
                    }
                    return r;
                }
            });
        }

        // The old weapon goes to the pawn's feet (unforbidden) or, when they aren't on a map, into their inventory.
        static void PutAwayWeapon(Pawn p, ThingWithComps old)
        {
            if (p.Spawned && p.Map != null && p.equipment.TryDropEquipment(old, out _, p.PositionHeld, forbid: false)) return;
            if (p.inventory != null && p.equipment.TryTransferEquipmentToContainer(old, p.inventory.innerContainer)) return;
            // Last resort (no inventory): still never delete it; drop it near the pawn if it has a map at all.
            p.equipment.Remove(old);
            if (p.MapHeld != null) GenPlace.TryPlaceThing(old, p.PositionHeld, p.MapHeld, ThingPlaceMode.Near);
            else if (p.inventory != null) p.inventory.innerContainer.TryAdd(old);
        }

        static void PutAwayApparel(Pawn p, Apparel worn)
        {
            if (p.Spawned && p.Map != null && p.apparel.TryDrop(worn, out _, p.PositionHeld, forbid: false)) return;
            p.apparel.Remove(worn);
            if (p.inventory != null && p.inventory.innerContainer.TryAdd(worn)) return;
            if (p.MapHeld != null) GenPlace.TryPlaceThing(worn, p.PositionHeld, p.MapHeld, ThingPlaceMode.Near);
        }

        static string PassionWord(Passion ps) => CheatCommon.Word("Rimling.Cheats.Passion.", ps.ToString());

        static string TraitLabel(Trait t, TraitDef td)
        {
            try { return t.LabelCap; } catch { return CheatCommon.LabelOf(td); }
        }

        // Plan-card line: what exactly will change, in the player's language (def labels, never raw defNames).
        static string DescribeEditArgs(JsonValue a)
        {
            var parts = new List<string>();
            var skills = a["skills"];
            if (skills != null && skills.IsObject && skills.Count > 0)
                parts.Add("Rimling.Cheats.EditPart.Skills".Translate().Formatted(string.Join(", ", skills.Obj.Select(kv => CheatCommon.LabelFor<SkillDef>(kv.Key) + " " + kv.Value.AsInt(0)))).ToString());
            var pass = a["passions"];
            if (pass != null && pass.IsObject && pass.Count > 0)
                parts.Add("Rimling.Cheats.EditPart.Passions".Translate().Formatted(string.Join(", ", pass.Obj.Select(kv => CheatCommon.LabelFor<SkillDef>(kv.Key) + ": " + PassionWord(CheatCommon.ParsePassion(kv.Value.AsString()))))).ToString());
            var at = a.GetStringList("add_traits");
            if (at.Count > 0) parts.Add("Rimling.Cheats.EditPart.TraitsAdd".Translate().Formatted(string.Join(", ", at.Select(CheatCommon.LabelFor<TraitDef>))).ToString());
            var rt = a.GetStringList("remove_traits");
            if (rt.Count > 0) parts.Add("Rimling.Cheats.EditPart.TraitsRemove".Translate().Formatted(string.Join(", ", rt.Select(CheatCommon.LabelFor<TraitDef>))).ToString());
            if (a.GetBool("heal")) parts.Add("Rimling.Cheats.EditPart.Heal".Translate().ToString());
            if (a.GetBool("remove_bad_hediffs")) parts.Add("Rimling.Cheats.EditPart.RemoveBad".Translate().ToString());
            if (a.Has("add_hediff")) parts.Add("Rimling.Cheats.EditPart.AddHediff".Translate().Formatted(CheatCommon.LabelFor<HediffDef>(a.GetString("add_hediff", ""))).ToString());
            if (a.Has("age")) parts.Add("Rimling.Cheats.EditPart.Age".Translate().Formatted(a.GetInt("age")).ToString());
            if (a.Has("give_weapon")) parts.Add("Rimling.Cheats.EditPart.Weapon".Translate().Formatted(CheatCommon.LabelFor<ThingDef>(a.GetString("give_weapon", ""))).ToString());
            var app = a.GetStringList("give_apparel");
            if (app.Count > 0) parts.Add("Rimling.Cheats.EditPart.Apparel".Translate().Formatted(string.Join(", ", app.Select(CheatCommon.LabelFor<ThingDef>))).ToString());
            var inv = a["give_inventory"];
            if (inv != null && inv.IsArray && inv.Count > 0)
                parts.Add("Rimling.Cheats.EditPart.Inventory".Translate().Formatted(string.Join(", ", inv.Arr.Select(iv => Math.Max(1, iv.GetInt("count", 1)) + "x " + CheatCommon.LabelFor<ThingDef>(iv.GetString("defName", ""))))).ToString());
            return parts.Count > 0 ? string.Join("; ", parts) : "…";
        }

        // ---------------- heal ----------------
        static void RegisterHeal()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "heal",
                Category = "cheat",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Fully heal a pawn: removes injuries, addictions and tendable/chronic/sickness hediffs and regrows lost natural body parts (parts replaced by prosthetics/bionics stay as they are). " +
                              "target='pawn' needs 'pawn' or 'pawn_id'; target='all_colonists' heals every free colonist on the map.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"target\":{\"type\":\"string\",\"enum\":[\"pawn\",\"all_colonists\"]},\"pawn\":{\"type\":\"string\"},\"pawn_id\":{\"type\":\"integer\"}},\"required\":[\"target\"]}",
                Preview = (ctx, a) =>
                {
                    string target = a.GetString("target", "pawn");
                    if (target == "all_colonists") return "Rimling.Cheats.Preview.Heal".Translate().Formatted("Rimling.Cheats.Word.AllColonists".Translate());
                    var p = PawnResolver.Resolve(ctx.Map, a, out _);
                    return "Rimling.Cheats.Preview.Heal".Translate().Formatted(p != null ? p.LabelShort : (a.GetString("pawn", "") ?? "?"));
                },
                Execute = (ctx, a) =>
                {
                    string target = a.GetString("target", "pawn");
                    if (target == "all_colonists")
                    {
                        int n = 0;
                        if (ctx.Map != null)
                            foreach (var p in ctx.Map.mapPawns.FreeColonists.ToList())
                            { try { CheatCommon.HealFully(p); n++; } catch { } }
                        var r = ToolResult.Success("Healed " + n + " colonist(s).");
                        if (n > 0) r.Changes.Add("Rimling.Cheats.Change.HealedCount".Translate().Formatted(n).ToString());
                        return r;
                    }
                    var pawn = PawnResolver.Resolve(ctx.Map, a, out var err);
                    if (pawn == null) return ToolResult.Fail("not_found", err);
                    CheatCommon.HealFully(pawn);
                    return ToolResult.Success("Healed " + pawn.LabelShort + ".").WithChange("Rimling.Cheats.Change.Healed".Translate().Formatted(pawn.LabelShort).ToString());
                }
            });
        }

        // ---------------- inspire ----------------
        static void RegisterInspire()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "inspire",
                Category = "cheat",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Bless a pawn with a flash of inspiration (a positive, temporary buff). Optional 'defName' picks a specific InspirationDef (see list_defs inspiration); omit for a random one.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"pawn\":{\"type\":\"string\"},\"pawn_id\":{\"type\":\"integer\"},\"defName\":{\"type\":\"string\"}},\"required\":[]}",
                Preview = (ctx, a) =>
                {
                    var p = PawnResolver.Resolve(ctx.Map, a, out _);
                    return "Rimling.Cheats.Preview.Inspire".Translate().Formatted(p != null ? p.LabelShort : (a.GetString("pawn", "") ?? "?"));
                },
                Execute = (ctx, a) =>
                {
                    var p = PawnResolver.Resolve(ctx.Map, a, out var err);
                    if (p == null) return ToolResult.Fail("not_found", err);
                    if (p.mindState?.inspirationHandler == null) return ToolResult.Fail("unavailable", p.LabelShort + " can't be inspired.");
                    var insp = CheatCommon.Def<InspirationDef>(a.GetString("defName", null))
                               ?? p.mindState.inspirationHandler.GetRandomAvailableInspirationDef()
                               ?? DefDatabase<InspirationDef>.AllDefsListForReading.RandomElementWithFallback();
                    if (insp == null) return ToolResult.Fail("failed", "No InspirationDef available.");
                    bool ok = p.mindState.inspirationHandler.TryStartInspiration(insp, null, sendLetter: false);
                    return ok ? ToolResult.Success("Inspired " + p.LabelShort + " with " + insp.defName + ".").WithChange("Rimling.Cheats.Change.Inspired".Translate().Formatted(p.LabelShort, CheatCommon.LabelOf(insp)).ToString())
                              : ToolResult.Fail("failed", p.LabelShort + " could not start inspiration " + insp.defName + " right now (maybe already inspired).");
                }
            });
        }
    }
}
