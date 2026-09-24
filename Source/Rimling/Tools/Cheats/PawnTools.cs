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
                              "add_traits[TraitDefName], remove_traits[TraitDefName] (see list_defs trait), heal(bool), remove_bad_hediffs(bool), add_hediff(HediffDefName), age(years), " +
                              "give_weapon(ThingDefName), give_apparel[ThingDefName], give_inventory[{defName,count}]. Skills/passions/traits/age can be undone; gear cannot.",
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

                    var ch = new List<string>();
                    var undoSkills = new Dictionary<SkillDef, (int level, Passion passion)>();
                    var undoTraitsAdded = new List<TraitDef>();
                    var undoTraitsRemoved = new List<Trait>();
                    long? undoAge = null;

                    try
                    {
                        var skills = a["skills"];
                        if (skills != null && skills.IsObject && p.skills != null)
                            foreach (var kv in skills.Obj)
                            {
                                var sd = CheatCommon.Def<SkillDef>(kv.Key); if (sd == null) continue;
                                var rec = p.skills.GetSkill(sd); if (rec == null) continue;
                                if (!undoSkills.ContainsKey(sd)) undoSkills[sd] = (rec.Level, rec.passion);
                                rec.Level = Mathf.Clamp(kv.Value.AsInt(rec.Level), 0, 20);
                                ch.Add("skill " + sd.defName + "=" + rec.Level);
                            }
                        var pass = a["passions"];
                        if (pass != null && pass.IsObject && p.skills != null)
                            foreach (var kv in pass.Obj)
                            {
                                var sd = CheatCommon.Def<SkillDef>(kv.Key); if (sd == null) continue;
                                var rec = p.skills.GetSkill(sd); if (rec == null) continue;
                                if (!undoSkills.ContainsKey(sd)) undoSkills[sd] = (rec.Level, rec.passion);
                                rec.passion = CheatCommon.ParsePassion(kv.Value.AsString());
                                ch.Add("passion " + sd.defName + "=" + rec.passion);
                            }
                        var at = a["add_traits"];
                        if (at != null && at.IsArray && p.story?.traits != null)
                            foreach (var tv in at.Arr)
                            {
                                var td = CheatCommon.Def<TraitDef>(tv.AsString()); if (td == null || p.story.traits.HasTrait(td)) continue;
                                int deg = (td.degreeDatas != null && td.degreeDatas.Count > 0) ? td.degreeDatas[0].degree : 0;
                                p.story.traits.GainTrait(new Trait(td, deg, true));
                                undoTraitsAdded.Add(td);
                                ch.Add("trait+" + td.defName);
                            }
                        var rt = a["remove_traits"];
                        if (rt != null && rt.IsArray && p.story?.traits != null)
                            foreach (var tv in rt.Arr)
                            {
                                var td = CheatCommon.Def<TraitDef>(tv.AsString()); if (td == null) continue;
                                var tr = p.story.traits.GetTrait(td); if (tr == null) continue;
                                p.story.traits.RemoveTrait(tr);
                                undoTraitsRemoved.Add(tr);
                                ch.Add("trait-" + td.defName);
                            }
                        if (a.GetBool("heal")) { CheatCommon.HealFully(p); ch.Add("healed"); }
                        if (a.GetBool("remove_bad_hediffs") && p.health != null)
                        {
                            var bad = p.health.hediffSet.hediffs.Where(h => h.def != null && h.def.isBad).ToList();
                            foreach (var h in bad) p.health.RemoveHediff(h);
                            if (bad.Count > 0) ch.Add("removed " + bad.Count + " bad hediffs");
                        }
                        var addH = a.GetString("add_hediff", null);
                        if (!string.IsNullOrEmpty(addH)) { var hd = CheatCommon.Def<HediffDef>(addH); if (hd != null) { p.health.AddHediff(hd); ch.Add("hediff+" + hd.defName); } }
                        if (a.Has("age"))
                        {
                            undoAge = p.ageTracker.AgeBiologicalTicks;
                            p.ageTracker.AgeBiologicalTicks = (long)(a.GetDouble("age") * 3600000.0);
                            ch.Add("age=" + a.GetInt("age"));
                        }

                        var weap = a.GetString("give_weapon", null);
                        if (!string.IsNullOrEmpty(weap) && p.equipment != null)
                        {
                            var def = CheatCommon.Def<ThingDef>(weap);
                            if (def != null)
                            {
                                var stuff = def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null;
                                if (ThingMaker.MakeThing(def, stuff) is ThingWithComps thing)
                                {
                                    if (p.equipment.Primary != null) p.equipment.Remove(p.equipment.Primary);
                                    p.equipment.AddEquipment(thing); ch.Add("weapon=" + def.defName);
                                    var ammo = CECompat.MakeAmmoFor(def);
                                    if (ammo != null && p.inventory != null) { p.inventory.innerContainer.TryAdd(ammo); ch.Add("ammo+" + ammo.def.defName + "x" + ammo.stackCount); }
                                }
                            }
                        }
                        var ap = a["give_apparel"];
                        if (ap != null && ap.IsArray && p.apparel != null)
                            foreach (var av in ap.Arr)
                            {
                                var def = CheatCommon.Def<ThingDef>(av.AsString()); if (def == null) continue;
                                var stuff = def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null;
                                if (ThingMaker.MakeThing(def, stuff) is Apparel appa) { p.apparel.Wear(appa, false); ch.Add("apparel+" + def.defName); }
                            }
                        var inv = a["give_inventory"];
                        if (inv != null && inv.IsArray && p.inventory != null)
                            foreach (var iv in inv.Arr)
                            {
                                var def = CheatCommon.Def<ThingDef>(iv.GetString("defName", null)); if (def == null) continue;
                                var thing = ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
                                thing.stackCount = Mathf.Max(1, iv.GetInt("count", 1));
                                p.inventory.innerContainer.TryAdd(thing); ch.Add("inv+" + def.defName + "x" + thing.stackCount);
                            }
                    }
                    catch (Exception e)
                    {
                        var partial = ToolResult.Fail("failed", "Edited " + p.LabelShort + " partially (" + string.Join(", ", ch) + "); error: " + e.Message);
                        partial.Changes.AddRange(ch);
                        return partial;
                    }

                    if (ch.Count == 0) return ToolResult.Success("No changes made to " + p.LabelShort + " (nothing matched).");

                    var r = ToolResult.Success("Edited " + p.LabelShort + ": " + string.Join(", ", ch));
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
                            }
                            if (pawnRef.story?.traits != null)
                            {
                                foreach (var td in undoTraitsAdded)
                                {
                                    var tr = pawnRef.story.traits.GetTrait(td);
                                    if (tr != null) pawnRef.story.traits.RemoveTrait(tr);
                                }
                                foreach (var tr in undoTraitsRemoved)
                                    if (!pawnRef.story.traits.HasTrait(tr.def)) pawnRef.story.traits.GainTrait(tr);
                            }
                            if (undoAge.HasValue) pawnRef.ageTracker.AgeBiologicalTicks = undoAge.Value;
                        }, "Rimling.Cheats.Undo.EditPawn".Translate().Formatted(p.LabelShort));
                    }
                    return r;
                }
            });
        }

        static string DescribeEditArgs(JsonValue a)
        {
            var parts = new List<string>();
            if (a["skills"] != null) parts.Add("skills");
            if (a["passions"] != null) parts.Add("passions");
            if (a["add_traits"] != null || a["remove_traits"] != null) parts.Add("traits");
            if (a.Has("age")) parts.Add("age");
            if (a.GetBool("heal") || a.GetBool("remove_bad_hediffs") || a.Has("add_hediff")) parts.Add("health");
            if (a.Has("give_weapon") || a["give_apparel"] != null || a["give_inventory"] != null) parts.Add("gear");
            return parts.Count > 0 ? string.Join(", ", parts) : "…";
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
                Description = "Fully heal a pawn: removes injuries, missing parts, addictions and tendable/chronic/sickness hediffs. " +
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
                        if (n > 0) r.Changes.Add("healed " + n + " colonists");
                        return r;
                    }
                    var pawn = PawnResolver.Resolve(ctx.Map, a, out var err);
                    if (pawn == null) return ToolResult.Fail("not_found", err);
                    CheatCommon.HealFully(pawn);
                    return ToolResult.Success("Healed " + pawn.LabelShort + ".").WithChange("healed " + pawn.LabelShort);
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
                    return ok ? ToolResult.Success("Inspired " + p.LabelShort + " with " + insp.defName + ".").WithChange("inspiration+" + insp.defName)
                              : ToolResult.Fail("failed", p.LabelShort + " could not start inspiration " + insp.defName + " right now (maybe already inspired).");
                }
            });
        }
    }
}
