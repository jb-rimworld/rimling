using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;
using Rimling.Core;

namespace Rimling.Tools.Cheats
{
    // Majestas' single "affect_group" (dev-tool style, targetless action on a whole group) split in two,
    // per tier: group_blessing (Cheat: heal/recruit/tame/release) and group_punishment (Destructive:
    // down/wound/kill/enslave). Same group vocabulary as list_defs' "group" hint below.
    [RimlingToolProvider]
    public static class GroupToolsProvider
    {
        const string GroupEnum = "\"colonists\",\"prisoners\",\"slaves\",\"enemies\",\"downed_enemies\",\"wild_animals\",\"all_humans\"";

        public static void Register()
        {
            RegisterBlessing();
            RegisterPunishment();
        }

        static void RegisterBlessing()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "group_blessing",
                Category = "cheat",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Apply a positive, targetless action to every pawn currently in a group (no need to name anyone). " +
                              "group: colonists|prisoners|slaves|enemies|downed_enemies|wild_animals|all_humans. action: heal|recruit (prisoners→colonists)|tame (wild animals→colony)|release.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"group\":{\"type\":\"string\",\"enum\":[" + GroupEnum + "]},\"action\":{\"type\":\"string\",\"enum\":[\"heal\",\"recruit\",\"tame\",\"release\"]}},\"required\":[\"group\",\"action\"]}",
                Preview = (ctx, a) => "Rimling.Cheats.Preview.GroupAction".Translate().Formatted(a.GetString("action", "") ?? "?", a.GetString("group", "") ?? "?"),
                Execute = (ctx, a) => RunGroupAction(ctx.Map, a, new[] { "heal", "recruit", "tame", "release" })
            });
        }

        static void RegisterPunishment()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "group_punishment",
                Category = "cheat",
                Tier = ToolTier.Destructive,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Apply a harmful, targetless action to every pawn currently in a group (no need to name anyone). " +
                              "group: colonists|prisoners|slaves|enemies|downed_enemies|wild_animals|all_humans. action: down|wound|kill|enslave.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"group\":{\"type\":\"string\",\"enum\":[" + GroupEnum + "]},\"action\":{\"type\":\"string\",\"enum\":[\"down\",\"wound\",\"kill\",\"enslave\"]}},\"required\":[\"group\",\"action\"]}",
                Preview = (ctx, a) => "Rimling.Cheats.Preview.GroupAction".Translate().Formatted(a.GetString("action", "") ?? "?", a.GetString("group", "") ?? "?"),
                Execute = (ctx, a) => RunGroupAction(ctx.Map, a, new[] { "down", "wound", "kill", "enslave" })
            });
        }

        static ToolResult RunGroupAction(Map map, JsonValue a, string[] allowedActions)
        {
            if (map == null) return ToolResult.Fail("unavailable", "No active map.");
            string group = a.GetString("group", null);
            string action = (a.GetString("action", null) ?? "").ToLowerInvariant();
            if (string.IsNullOrEmpty(group) || string.IsNullOrEmpty(action)) return ToolResult.Fail("invalid_args", "Need 'group' and 'action'.");
            if (Array.IndexOf(allowedActions, action) < 0) return ToolResult.Fail("invalid_args", "action must be one of: " + string.Join(", ", allowedActions));

            var pawns = CheatCommon.GetGroup(map, group);
            if (pawns.Count == 0) return ToolResult.Success("No pawns in group '" + group + "' right now.");

            int n = 0;
            var errs = new List<string>();
            foreach (var p in pawns.ToList())
            {
                try
                {
                    switch (action)
                    {
                        case "heal": CheatCommon.HealFully(p); n++; break;
                        case "down": HealthUtility.DamageUntilDowned(p); n++; break;
                        case "wound": p.TakeDamage(new DamageInfo(DamageDefOf.Cut, UnityEngine.Random.Range(6f, 16f))); n++; break;
                        case "kill": p.Kill(null); n++; break;
                        case "recruit": if (MakeColonist(p)) n++; break;
                        case "tame": if (p.RaceProps != null && p.RaceProps.Animal) { p.SetFaction(Faction.OfPlayer); n++; } break;
                        case "enslave": if (p.guest != null) { p.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Slave); n++; } break;
                        case "release": if (p.guest != null) { p.guest.SetGuestStatus(null); n++; } break;
                    }
                }
                catch (Exception e) { errs.Add(p.LabelShort + ": " + e.Message); RLog.Exception("group_action " + action, e); }
            }
            var r = ToolResult.Success(action + " applied to " + n + "/" + pawns.Count + " in '" + group + "'.");
            if (n > 0) r.Changes.Add(action + " x" + n + " (" + group + ")");
            return r;
        }

        static bool MakeColonist(Pawn p)
        {
            if (p == null) return false;
            try
            {
                if (p.guest != null) p.guest.SetGuestStatus(null);
                if (p.Faction != Faction.OfPlayer) p.SetFaction(Faction.OfPlayer);
                p.workSettings?.EnableAndInitializeIfNotAlreadyInitialized();
                return true;
            }
            catch { return false; }
        }
    }
}
