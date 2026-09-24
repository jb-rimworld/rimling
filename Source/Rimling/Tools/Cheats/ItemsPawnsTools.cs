using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;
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
                              "If Combat Extended is active, ranged weapons automatically get matching ammo alongside them.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"items\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{" +
                    "\"defName\":{\"type\":\"string\"},\"count\":{\"type\":\"integer\"},\"quality\":{\"type\":\"string\"},\"stuff\":{\"type\":\"string\"}},\"required\":[\"defName\"]}}},\"required\":[\"items\"]}",
                Preview = (ctx, a) =>
                {
                    var spec = a["items"];
                    string list = spec != null && spec.IsArray
                        ? string.Join(", ", spec.Arr.Select(it => Math.Max(1, it.GetInt("count", 1)) + "x " + (it.GetString("defName", "") ?? "?")))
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
                    foreach (var it in spec.Arr)
                    {
                        var def = CheatCommon.Def<ThingDef>(it.GetString("defName", null));
                        if (def == null) { made.Add("(unknown defName '" + it.GetString("defName", "") + "' skipped)"); continue; }
                        int count = Mathf.Max(1, it.GetInt("count", 1));
                        ThingDef stuff = CheatCommon.Def<ThingDef>(it.GetString("stuff", null));
                        if (stuff == null && def.MadeFromStuff) stuff = GenStuff.DefaultStuffFor(def);
                        int remaining = count;
                        int stackMax = Math.Max(1, def.stackLimit);
                        int guard = 0;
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
                            things.Add(t);
                            remaining -= c;
                        }
                        made.Add(count + "x " + def.label);
                    }
                    if (things.Count == 0) return ToolResult.Fail("invalid_args", "No valid items (check defNames with list_defs item/weapon/apparel).");

                    foreach (var t in things.ToList())
                        if (t?.def != null && t.def.IsRangedWeapon)
                        {
                            var ammo = CECompat.MakeAmmoFor(t.def);
                            if (ammo != null) { things.Add(ammo); made.Add(ammo.stackCount + "x " + ammo.def.label + " (ammo)"); }
                        }

                    float giftMv = 0f;
                    foreach (var t in things) { try { giftMv += t.MarketValue * t.stackCount; } catch { } }

                    try { DropPodUtility.DropThingsNear(PlaceFinder.DropSpot(map), map, things, 110, false, false, true, false); }
                    catch (Exception e) { return ToolResult.Fail("failed", "Drop failed: " + e.Message); }

                    var r = ToolResult.Success("Dropped: " + string.Join(", ", made) + " (≈" + (int)giftMv + " market value).",
                        JsonValue.NewObject().Set("marketValue", giftMv));
                    r.Changes.AddRange(made);
                    return r;
                }
            });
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
                              "'corpse' (spawn already dead), or 'hostile' (spawn as an attacking enemy faction — needs the Destructive permission). kind = PawnKindDef (see list_defs pawn_kind), default Colonist. " +
                              "xenotype optional (see list_defs xenotype).",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"kind\":{\"type\":\"string\"},\"xenotype\":{\"type\":\"string\"},\"count\":{\"type\":\"integer\"}," +
                    "\"mode\":{\"type\":\"string\",\"enum\":[\"join\",\"gift\",\"prisoner\",\"corpse\",\"hostile\"]},\"age\":{\"type\":\"number\"}},\"required\":[\"mode\"]}",
                Preview = (ctx, a) =>
                {
                    string mode = a.GetString("mode", "join");
                    int count = Mathf.Clamp(a.GetInt("count", 1), 1, 10);
                    var kind = CheatCommon.Def<PawnKindDef>(a.GetString("kind", null)) ?? PawnKindDefOf.Colonist;
                    return "Rimling.Cheats.Preview.SpawnPawns".Translate().Formatted(count, kind.label, mode);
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
                    var kind = CheatCommon.Def<PawnKindDef>(a.GetString("kind", null)) ?? PawnKindDefOf.Colonist;
                    var xeno = CheatCommon.Def<XenotypeDef>(a.GetString("xenotype", null));
                    Faction fac = mode == "hostile" ? Find.FactionManager.RandomEnemyFaction()
                                : (mode == "join" || mode == "gift") ? Faction.OfPlayer
                                : null;
                    if (mode == "hostile" && fac == null)
                        return ToolResult.Fail("unavailable", "No enemy factions available right now (all defeated, or a peaceful scenario) — cannot spawn a hostile pawn.");

                    int done = 0;
                    var spawned = new List<Pawn>();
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
                        catch (Exception e) { return ToolResult.Fail("failed", "Pawn generation failed: " + e.Message); }

                        IntVec3 cell = PlaceFinder.GroundSpot(map);
                        GenSpawn.Spawn(pawn, cell, map);
                        if (mode == "prisoner") { try { pawn.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner); } catch { } }
                        if (mode == "corpse") { try { pawn.Kill(null); } catch { } }
                        spawned.Add(pawn);
                        done++;
                    }
                    if (done == 0) return ToolResult.Fail("failed", "No pawns were spawned.");

                    var r = ToolResult.Success($"Spawned {done}x {kind.label} (mode={mode}{(xeno != null ? ", xeno=" + xeno.defName : "")}).",
                        JsonValue.NewObject().Set("count", done).Set("pawnIds", JsonValue.ArrayOf(spawned.Select(p => p.thingIDNumber.ToString()))));
                    r.Changes.Add(done + "x " + kind.label + " (" + mode + ")");
                    return r;
                }
            });
        }
    }
}
