using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI.Group;
using Rimling.Core;

namespace Rimling.Tools.Cheats
{
    // Cheat-tier tools that bring things onto the map: give_items, spawn_pawns.
    [RimlingToolProvider]
    public static class ItemsPawnsToolsProvider
    {
        public static void Register()
        {
            RegisterGiveItems();
            RegisterSpawnPawns();
        }

        static void RegisterGiveItems()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "give_items",
                Category = "cheat",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Drop items from the sky near the colony. items:[{defName,count,quality?,stuff?}]. See list_defs item/weapon/apparel for exact defNames. " +
                              "Only real items; furniture/art that can be packed up (minifiable buildings) arrives packed. People and animals are not items: use spawn_pawns. " +
                              "If Combat Extended is active, ranged weapons automatically get matching ammo alongside them.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"items\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{" +
                    "\"defName\":{\"type\":\"string\"},\"count\":{\"type\":\"integer\"},\"quality\":{\"type\":\"string\"},\"stuff\":{\"type\":\"string\"}},\"required\":[\"defName\"]}}},\"required\":[\"items\"]}",
                Preview = (ctx, a) =>
                {
                    var spec = a["items"];
                    string list = spec != null && spec.IsArray
                        ? string.Join(", ", spec.Arr.Select(it => Math.Max(1, it.GetInt("count", 1)) + "x " + CheatCommon.LabelFor<ThingDef>(it.GetString("defName", ""))))
                        : "?";
                    return "Rimling.Cheats.Preview.GiveItems".Translate().Formatted(list);
                },
                Execute = (ctx, a) =>
                {
                    var map = ctx.Map;
                    if (map == null) return ToolResult.Fail("unavailable", "No active map.");
                    var spec = a["items"];
                    if (spec == null || !spec.IsArray || spec.Count == 0) return ToolResult.Fail("invalid_args", "No items specified.");

                    var things = new List<Thing>();
                    var made = new List<string>();
                    var skipped = new List<string>();
                    foreach (var it in spec.Arr)
                    {
                        string name = it.GetString("defName", null);
                        var def = CheatCommon.DefOrLabel<ThingDef>(name);
                        if (def == null) { skipped.Add(CheatCommon.NotFound("item", name, CheatCommon.Suggest<ThingDef>(name, IsGivableItem), "item")); continue; }
                        if (!IsGivableItem(def)) { skipped.Add(NotAnItem(def)); continue; }
                        int count = Mathf.Clamp(it.GetInt("count", 1), 1, 100000);
                        bool minify = def.category == ThingCategory.Building;
                        ThingDef stuff = CheatCommon.DefOrLabel<ThingDef>(it.GetString("stuff", null));
                        if (stuff != null && (!def.MadeFromStuff || !stuff.IsStuff || !stuff.stuffProps.CanMake(def))) stuff = null;
                        if (stuff == null && def.MadeFromStuff) stuff = GenStuff.DefaultStuffFor(def);
                        int remaining = count;
                        int stackMax = minify ? 1 : Math.Max(1, def.stackLimit);
                        int guard = 0;
                        int delivered = 0;
                        while (remaining > 0 && guard++ < 200)
                        {
                            Thing t = ThingMaker.MakeThing(def, stuff);
                            int c = Math.Min(remaining, stackMax);
                            t.stackCount = c;
                            var q = it.GetString("quality", null);
                            if (!string.IsNullOrEmpty(q) && CheatCommon.TryParseQuality(q, out var qc))
                            {
                                var cq = t.TryGetComp<CompQuality>();
                                cq?.SetQuality(qc, ArtGenerationContext.Outsider);
                            }
                            if (minify)
                            {
                                var packed = t.MakeMinified();
                                if (packed == null) { t.Destroy(); break; }
                                t = packed;
                            }
                            things.Add(t);
                            remaining -= c;
                            delivered += c;
                        }
                        if (delivered > 0) made.Add(delivered + "x " + CheatCommon.LabelOf(def));
                    }
                    if (things.Count == 0)
                        return ToolResult.Fail("invalid_args", "No valid items. " + string.Join(" ", skipped) + " (check defNames with list_defs item/weapon/apparel).");

                    foreach (var t in things.ToList())
                        if (t?.def != null && t.def.IsRangedWeapon)
                        {
                            var ammo = CECompat.MakeAmmoFor(t.def);
                            if (ammo != null) { things.Add(ammo); made.Add(ammo.stackCount + "x " + CheatCommon.LabelOf(ammo.def)); }
                        }

                    float giftMv = 0f;
                    foreach (var t in things) { try { giftMv += t.MarketValue * t.stackCount; } catch { } }

                    try { DropPodUtility.DropThingsNear(PlaceFinder.DropSpot(map), map, things, 110, false, false, true, false); }
                    catch (Exception e) { return ToolResult.Fail("failed", "Drop failed: " + e.Message); }

                    string text = "Dropped: " + string.Join(", ", made) + " (≈" + (int)giftMv + " market value).";
                    if (skipped.Count > 0) text += " Skipped: " + string.Join(" ", skipped);
                    var r = ToolResult.Success(text, JsonValue.NewObject().Set("marketValue", giftMv));
                    r.Changes.Add("Rimling.Cheats.Change.Delivered".Translate().Formatted(string.Join(", ", made)).ToString());
                    return r;
                }
            });
        }

        // Real, carryable items (what list_defs item shows) plus packable buildings (furniture, art), which are
        // delivered minified. Never pawns, corpses, plants, filth, blueprints/frames, or the empty minified/unfinished
        // wrappers themselves (they need an inner thing / a recipe and break when made on their own).
        public static bool IsGivableItem(ThingDef def)
        {
            if (def == null || def.IsCorpse || def.IsBlueprint || def.IsFrame || def.destroyOnDrop) return false;
            var cls = def.thingClass;
            if (cls != null && (typeof(Pawn).IsAssignableFrom(cls) || typeof(MinifiedThing).IsAssignableFrom(cls) || typeof(UnfinishedThing).IsAssignableFrom(cls))) return false;
            if (def.category == ThingCategory.Item) return true;
            return def.category == ThingCategory.Building && def.Minifiable;
        }

        public static string NotAnItem(ThingDef def)
        {
            if (def.category == ThingCategory.Pawn) return def.defName + " is a creature, not an item: use spawn_pawns (kind = a PawnKindDef, see list_defs pawn_kind).";
            return def.defName + " is not an item that can be delivered (" + def.category + ").";
        }

        static void RegisterSpawnPawns()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "spawn_pawns",
                Category = "cheat",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Spawn pawns near the colony. mode: 'join' (become colonists), 'gift' (spawn as colonists, framed as a gift), 'prisoner' (spawn as a bound prisoner), " +
                              "'corpse' (spawn already dead), or 'hostile' (enemies that arrive at the map edge and attack — needs the Destructive permission). kind = PawnKindDef (see list_defs pawn_kind), " +
                              "default Colonist. xenotype optional (see list_defs xenotype). An unknown kind or xenotype is an error, never a silent fallback.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"kind\":{\"type\":\"string\"},\"xenotype\":{\"type\":\"string\"},\"count\":{\"type\":\"integer\"}," +
                    "\"mode\":{\"type\":\"string\",\"enum\":[\"join\",\"gift\",\"prisoner\",\"corpse\",\"hostile\"]},\"age\":{\"type\":\"number\"}},\"required\":[\"mode\"]}",
                Preview = (ctx, a) =>
                {
                    string mode = (a.GetString("mode", "join") ?? "join").Trim().ToLowerInvariant();
                    int count = Mathf.Clamp(a.GetInt("count", 1), 1, 10);
                    string kindName = a.GetString("kind", null);
                    string kind = string.IsNullOrEmpty(kindName) ? CheatCommon.LabelOf(PawnKindDefOf.Colonist) : CheatCommon.LabelFor<PawnKindDef>(kindName);
                    return "Rimling.Cheats.Preview.SpawnPawns".Translate().Formatted(count, kind, CheatCommon.Word("Rimling.Cheats.SpawnMode.", mode));
                },
                Execute = (ctx, a) =>
                {
                    var map = ctx.Map;
                    if (map == null) return ToolResult.Fail("unavailable", "No active map.");
                    string mode = (a.GetString("mode", "join") ?? "join").Trim().ToLowerInvariant();
                    if (mode != "join" && mode != "gift" && mode != "prisoner" && mode != "corpse" && mode != "hostile")
                        return ToolResult.Fail("invalid_args", "mode must be join|gift|prisoner|corpse|hostile.");

                    if (mode == "hostile" && !ToolRegistry.TierAllowed(ToolTier.Destructive, out var why))
                        return ToolResult.Fail("forbidden", why);

                    int count = Mathf.Clamp(a.GetInt("count", 1), 1, 10);
                    // A given but unknown kind/xenotype is an error, never a silent "colonist" / "baseliner" fallback.
                    string kindName = a.GetString("kind", null);
                    var kind = string.IsNullOrWhiteSpace(kindName) ? PawnKindDefOf.Colonist : CheatCommon.DefOrLabel<PawnKindDef>(kindName);
                    if (kind == null) return ToolResult.Fail("not_found", CheatCommon.NotFound("PawnKindDef", kindName, CheatCommon.Suggest<PawnKindDef>(kindName), "pawn_kind"));
                    string xenoName = a.GetString("xenotype", null);
                    XenotypeDef xeno = null;
                    if (!string.IsNullOrWhiteSpace(xenoName))
                    {
                        xeno = CheatCommon.DefOrLabel<XenotypeDef>(xenoName);
                        if (xeno == null) return ToolResult.Fail("not_found", CheatCommon.NotFound("XenotypeDef", xenoName, CheatCommon.Suggest<XenotypeDef>(xenoName), "xenotype"));
                    }
                    Faction fac = mode == "hostile" ? Find.FactionManager.RandomEnemyFaction()
                                : (mode == "join" || mode == "gift") ? Faction.OfPlayer
                                : null;
                    if (mode == "hostile" && fac == null)
                        return ToolResult.Fail("unavailable", "No enemy factions available right now (all defeated, or a peaceful scenario) — cannot spawn a hostile pawn.");

                    // Attackers come in from the map edge (like a raid), everyone else appears near the colony.
                    IntVec3 entry = IntVec3.Invalid;
                    if (mode == "hostile")
                    {
                        if (!RCellFinder.TryFindRandomPawnEntryCell(out entry, map, CellFinder.EdgeRoadChance_Hostile))
                            entry = IntVec3.Invalid;
                    }

                    var spawned = new List<Pawn>();
                    string genError = null;
                    for (int i = 0; i < count; i++)
                    {
                        Pawn pawn;
                        try
                        {
                            float? age = a.Has("age") ? (float?)a.GetDouble("age") : null;
                            var req = new PawnGenerationRequest(kind, fac, PawnGenerationContext.NonPlayer, -1,
                                forceGenerateNewPawn: true, fixedBiologicalAge: age, forcedXenotype: xeno);
                            pawn = PawnGenerator.GeneratePawn(req);
                        }
                        catch (Exception e) { genError = e.Message; break; }

                        IntVec3 cell = entry.IsValid ? CellFinder.RandomClosewalkCellNear(entry, map, 4) : PlaceFinder.GroundSpot(map);
                        GenSpawn.Spawn(pawn, cell, map);
                        if (mode == "prisoner") { try { pawn.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner); } catch { } }
                        if (mode == "corpse") { try { pawn.Kill(null); } catch { } }
                        spawned.Add(pawn);
                    }
                    int done = spawned.Count;
                    if (done == 0) return ToolResult.Fail("failed", "No pawns were spawned" + (genError != null ? ": " + genError : "."));

                    // Without a lord a spawned enemy just stands there; give them the raid AI.
                    if (mode == "hostile" && fac != null)
                    {
                        try { LordMaker.MakeNewLord(fac, new LordJob_AssaultColony(fac), map, spawned.Where(p => p.Spawned && !p.Dead)); }
                        catch (Exception e) { RLog.Exception("spawn_pawns hostile lord", e); }
                    }

                    var r = ToolResult.Success($"Spawned {done}x {kind.label} (mode={mode}{(xeno != null ? ", xeno=" + xeno.defName : "")})" + (genError != null ? "; generation stopped early: " + genError : "") + ".",
                        JsonValue.NewObject().Set("count", done).Set("pawnIds", JsonValue.ArrayOf(spawned.Select(p => p.thingIDNumber.ToString()))));
                    r.Changes.Add("Rimling.Cheats.Change.Spawned".Translate().Formatted(done, CheatCommon.LabelOf(kind), CheatCommon.Word("Rimling.Cheats.SpawnMode.", mode)).ToString());
                    return r;
                }
            });
        }
    }
}
