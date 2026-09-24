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
                              "group: colonists|prisoners|slaves|enemies|downed_enemies|wild_animals|all_humans. action: heal|recruit (prisoners→colonists)|tame (wild animals→colony)|release (only prisoners/slaves of the colony: they are set free and leave).",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"group\":{\"type\":\"string\",\"enum\":[" + GroupEnum + "]},\"action\":{\"type\":\"string\",\"enum\":[\"heal\",\"recruit\",\"tame\",\"release\"]}},\"required\":[\"group\",\"action\"]}",
                Preview = (ctx, a) => "Rimling.Cheats.Preview.GroupAction".Translate().Formatted(ActionWord(a.GetString("action", "")), GroupWord(a.GetString("group", ""))),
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
                              "group: colonists|prisoners|slaves|enemies|downed_enemies|wild_animals|all_humans. action: down|wound|kill|enslave (needs the Ideology DLC; never the colony's own colonists).",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"group\":{\"type\":\"string\",\"enum\":[" + GroupEnum + "]},\"action\":{\"type\":\"string\",\"enum\":[\"down\",\"wound\",\"kill\",\"enslave\"]}},\"required\":[\"group\",\"action\"]}",
                Preview = (ctx, a) => "Rimling.Cheats.Preview.GroupAction".Translate().Formatted(ActionWord(a.GetString("action", "")), GroupWord(a.GetString("group", ""))),
                Execute = (ctx, a) => RunGroupAction(ctx.Map, a, new[] { "down", "wound", "kill", "enslave" })
            });
        }

        static string ActionWord(string action) => CheatCommon.Word("Rimling.Cheats.Action.", action);
        static string GroupWord(string group) => CheatCommon.Word("Rimling.Cheats.Group.", group);

        static ToolResult RunGroupAction(Map map, JsonValue a, string[] allowedActions)
        {
            if (map == null) return ToolResult.Fail("unavailable", "No active map.");
            string group = a.GetString("group", null);
            string action = (a.GetString("action", null) ?? "").ToLowerInvariant();
            if (string.IsNullOrEmpty(group) || string.IsNullOrEmpty(action)) return ToolResult.Fail("invalid_args", "Need 'group' and 'action'.");
            if (Array.IndexOf(allowedActions, action) < 0) return ToolResult.Fail("invalid_args", "action must be one of: " + string.Join(", ", allowedActions));
            if (action == "enslave" && !ModsConfig.IdeologyActive)
                return ToolResult.Fail("unavailable", "Slavery needs the Ideology DLC, which isn't active in this game.");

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
                        case "enslave": if (Enslave(p)) n++; break;
                        case "release": if (Release(p)) n++; break;
                    }
                }
                catch (Exception e) { errs.Add(p.LabelShort + ": " + e.Message); RLog.Exception("group_action " + action, e); }
            }
            var r = ToolResult.Success(action + " applied to " + n + "/" + pawns.Count + " in '" + group + "'." + (errs.Count > 0 ? " Errors: " + string.Join("; ", errs) : ""));
            if (n > 0) r.Changes.Add("Rimling.Cheats.Change.Group".Translate().Formatted(ActionWord(action), GroupWord(group), n).ToString());
            return r;
        }

        // The vanilla recruit path (royal titles, apparel locks, guest status, faction) — works for faction-less
        // prisoners and wild people too.
        static bool MakeColonist(Pawn p)
        {
            if (p == null || p.Dead) return false;
            if (p.Faction == Faction.OfPlayer && !p.IsPrisoner && !p.IsSlave) return false;   // already one of ours
            try
            {
                RecruitUtility.Recruit(p, Faction.OfPlayer);
                p.workSettings?.EnableAndInitializeIfNotAlreadyInitialized();
                return true;
            }
            catch (Exception e) { RLog.Exception("group recruit", e); return false; }
        }

        // Like the warden's "release"/"emancipate": the pawn is marked released and walks off the map (or stays, if
        // it belongs here) instead of standing as a free, possibly hostile pawn inside the prison.
        static bool Release(Pawn p)
        {
            if (p?.guest == null) return false;
            if (p.IsPrisonerOfColony) { GenGuest.PrisonerRelease(p); return true; }
            if (p.IsSlaveOfColony) { GenGuest.SlaveRelease(p); return true; }
            return false;
        }

        static bool Enslave(Pawn p)
        {
            if (p?.guest == null || p.RaceProps == null || !p.RaceProps.Humanlike) return false;
            if (p.IsSlave) return false;
            if (p.Faction == Faction.OfPlayer && !p.IsPrisoner) return false;   // never the colony's own colonists
            if (p.Faction != null && p.Faction.def != null && p.Faction.def.hidden) p.SetFactionDirect(null);   // as GenGuest.TryEnslavePrisoner
            p.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Slave);
            try { p.apparel?.UnlockAll(); } catch { }
            return p.IsSlave;
        }
    }
}
