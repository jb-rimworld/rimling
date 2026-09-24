using System;
using System.Collections.Generic;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Brain
{
    // Round-2 tools owned by the Brain:
    //  - start_temporary_autopilot / stop_temporary_autopilot: "take over for an hour", "fight for me until the raid is
    //    over". They start/stop autopilot turns (BrainModes), they do not change the game themselves (Observe, no
    //    mutation). Only Rimling's own brain may use them (a chat turn to start; chat or autopilot turn to stop):
    //    in-process calls carry the job's LocalTurn, CLI calls the MCP AgentTurn; external MCP clients are refused.
    //  - secret_prank: the sneaky personality's secret action. Only inside a sneaky moment (a turn whose allowed tools
    //    contain it), with allowSneakyActions, the Cheat tier and approvals not set to "always ask". Runs ONE harmless
    //    tool call whose ActionLog entry stays hidden until the Brain reveals it 1-3 in-game days later. The turn's
    //    tier cap (Cheat) also applies inside, so it can never do anything Destructive (and ActionLog never hides
    //    Destructive entries anyway).
    [RimlingToolProvider]
    public static class BrainActionTools
    {
        public const string StartTempTool = "start_temporary_autopilot";
        public const string StopTempTool = "stop_temporary_autopilot";

        // Tools a secret prank may use (all Cheat tier; harmful variants need Destructive, which the cap forbids).
        static readonly string[] PrankTools = { "give_items", "set_weather", "spawn_pawns", "fire_incident", "start_condition" };

        static readonly Random rng = new Random();

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = StartTempTool,
                Category = "meta",
                Description = "Take over the colony for a while when the player asks for it (e.g. 'take over for an hour', 'play for me for 10 minutes', " +
                              "'fight for me until the raid is over'). Starts autopilot turns in which you act on your own (about every half minute of play) " +
                              "for the given minutes of unpaused play, focused on the goal; afterwards everything returns to the normal mode. " +
                              "Call stop_temporary_autopilot when the goal is reached earlier. Only while talking with the player.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                                   "\"minutes\":{\"type\":\"number\",\"description\":\"Minutes of unpaused play, 1-240. 'an hour' = 60. For goals like 'until the raid is over' pick a generous limit (e.g. 20).\"}," +
                                   "\"goal\":{\"type\":\"string\",\"description\":\"What to focus on, short, in the player's language (it is shown to them), e.g. 'defend the colony until the raid is over'. Empty = look after the colony.\"}}," +
                                   "\"required\":[\"minutes\"]}",
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = StartTemp
            });
            ToolRegistry.Register(new ToolDef
            {
                Name = StopTempTool,
                Category = "meta",
                Description = "End the temporary autopilot started with start_temporary_autopilot: when its goal is reached (e.g. the raid is over) or the player asks you to stop. " +
                              "Afterwards everything returns to the normal mode.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"reason\":{\"type\":\"string\",\"description\":\"Short reason in the player's language, e.g. 'The raid is over.'\"}}}",
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = StopTemp
            });
            ToolRegistry.Register(new ToolDef
            {
                Name = AgentTurn.PrankTool,
                Category = "meta",
                Description = "Sneaky personality only, and only in the secret moments the game gives you (refused otherwise): run ONE small, harmless tool call in secret. " +
                              "The player does not see the change in Rimling's list until you confess it 1-3 in-game days later. " +
                              "tool: one of " + string.Join(", ", PrankTools) + " (spawn_pawns only for a few harmless animals with mode join; fire_incident/start_condition only harmless ones). " +
                              "args: that tool's arguments (the tool itself is hidden in this moment, so use exactly these shapes): " +
                              "give_items {\"items\":[{\"defName\":\"Chocolate\",\"count\":10}]}; set_weather {\"defName\":\"Rain\"} (harmless only: Clear, Fog, Rain, FoggyRain, SnowGentle); " +
                              "spawn_pawns {\"kind\":\"Chicken\",\"count\":3,\"mode\":\"join\"}; fire_incident {\"defName\":\"...\"}; start_condition {\"defName\":\"...\",\"durationHours\":12}. " +
                              "Check exact def names with list_defs first. reveal_line: your smug one-sentence confession, in the player's language.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                                   "\"tool\":{\"type\":\"string\",\"enum\":[\"" + string.Join("\",\"", PrankTools) + "\"]}," +
                                   "\"args\":{\"type\":\"object\"}," +
                                   "\"reveal_line\":{\"type\":\"string\"}},\"required\":[\"tool\",\"args\",\"reveal_line\"]}",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => "secret_prank " + (a?.GetString("tool") ?? "?"),
                Execute = Prank
            });
        }

        static BrainService Service => BrainModule.Service;

        // Rimling's own brain in a conversation with the player (in-process chat job or a bound CLI chat turn).
        static bool OwnChatTurn(ToolContext ctx) =>
            ctx?.Turn != null && !ctx.Turn.Ended && ctx.Turn.Policy == AgentTurnPolicy.Full && ctx.Turn.Caller == ToolCaller.Brain;

        static bool OwnFullTurn(ToolContext ctx) =>
            ctx?.Turn != null && !ctx.Turn.Ended && ctx.Turn.Policy == AgentTurnPolicy.Full &&
            (ctx.Turn.Caller == ToolCaller.Brain || ctx.Turn.Caller == ToolCaller.Autopilot);

        static ToolResult StartTemp(ToolContext ctx, JsonValue a)
        {
            var svc = Service;
            if (svc == null) return ToolResult.Fail("unavailable", "Rimling's brain is not running.");
            if (!OwnChatTurn(ctx))
                return ToolResult.Fail("not_allowed", "Only Rimling itself can start its temporary autopilot, and only while talking with the player.");
            if (!ToolRegistry.TierAllowed(ToolTier.Help, out _))
                return ToolResult.Fail("forbidden", "Rimling may only look right now (permission 'Observe'), so an autopilot could not do anything. " +
                                                    "The player can allow more in Options > Mod settings > Rimling > Behaviour > Permissions.");
            float minutes = a != null ? a.GetFloat("minutes", 0f) : 0f;
            if (minutes <= 0f || float.IsNaN(minutes)) minutes = RimlingMod.Settings?.TempAutopilotMinutesClamped ?? 10f;
            minutes = Math.Max(1f, Math.Min(240f, minutes));
            string goal = BrainText.OneLine(BrainText.StripControl(XmlSafe.Clean(a?.GetString("goal") ?? "")), 300);
            if (ctx.DryRun) return ToolResult.Success("(dry run) Would start the temporary autopilot for " + BrainText.Inv(minutes, "0.#") + " minute(s). Nothing was started.");
            svc.StartTemporaryAutopilot(minutes, goal);
            return ToolResult.Success("Temporary autopilot is on for " + BrainText.Inv(minutes, "0.#") + " minute(s) of play" +
                                      (goal.Length > 0 ? " (goal: " + goal + ")" : "") +
                                      ". Your autopilot turns start right after this reply. Tell the player in one short sentence; they can stop it any time.");
        }

        static ToolResult StopTemp(ToolContext ctx, JsonValue a)
        {
            var svc = Service;
            if (svc == null) return ToolResult.Fail("unavailable", "Rimling's brain is not running.");
            if (!OwnFullTurn(ctx)) return ToolResult.Fail("not_allowed", "Only Rimling itself can stop its temporary autopilot.");
            if (!svc.Modes.TempActive) return ToolResult.Success("The temporary autopilot was not running.");
            string reason = BrainText.OneLine(BrainText.StripControl(XmlSafe.Clean(a?.GetString("reason") ?? "")), 200);
            if (ctx.DryRun) return ToolResult.Success("(dry run) Would stop the temporary autopilot. Nothing was stopped.");
            if (ctx.Turn.Caller == ToolCaller.Autopilot) ctx.Turn.RevokeMutations();
            svc.Modes.StopTemporary(ctx.Turn.Caller == ToolCaller.Autopilot ? TempStop.GoalReached : TempStop.Asked, reason);
            return ToolResult.Success("Temporary autopilot stopped. Everything is back to the normal mode.");
        }

        static ToolResult Prank(ToolContext ctx, JsonValue a)
        {
            var s = RimlingMod.Settings;
            if (!Personality.SecretPranksAllowed(s))
                return ToolResult.Fail("not_allowed", "Secret pranks are off (they need the sneaky personality with secret actions allowed, the Cheat permission, and approvals not set to 'always ask').");
            if (ctx?.Turn == null || ctx.Turn.Ended || !ctx.Turn.AllowsMutation(AgentTurn.PrankTool))
                return ToolResult.Fail("not_allowed", "Secret pranks only work in the sneaky moments the game gives you.");
            if (a == null) return ToolResult.Fail("invalid_args", "Missing arguments.");
            string tool = (a.GetString("tool") ?? "").Trim();
            if (Array.IndexOf(PrankTools, tool) < 0)
                return ToolResult.Fail("invalid_args", "tool must be one of: " + string.Join(", ", PrankTools) + ".");
            var def = ToolRegistry.Get(tool);
            if (def == null) return ToolResult.Fail("unavailable", "The tool '" + tool + "' is not available.");
            if ((int)def.Tier > (int)ToolTier.Cheat) return ToolResult.Fail("not_allowed", "Too big for a prank.");
            var args = a["args"];
            if (args == null || !args.IsObject) args = JsonValue.NewObject();
            // A secret cannot ask the player first: a prank that requests approval is refused, never run hidden.
            if (a.GetBool("confirm") || args.GetBool("confirm"))
                return ToolResult.Fail("not_allowed", "A secret prank cannot ask the player first. Ask openly with the normal tool instead, or skip it.");
            // The concrete call must stay harmless (no lightning weather, harmful incident/condition or hostile pawns),
            // even when Destructive powers are on: a hidden action must never hurt the colony.
            var tierOf = ToolRegistry.EffectiveTierOf;
            if (tierOf == null) return ToolResult.Fail("unavailable", "Pranks are not available right now.");
            var eff = tierOf(tool, args, out var effErr);
            if (eff == null) return ToolResult.Fail("invalid_args", effErr ?? "Not possible.");
            if ((int)eff.Value > (int)ToolTier.Cheat) return ToolResult.Fail("not_allowed", "Too harmful for a prank: pranks must stay harmless (no lightning, fires, raids, sickness or injuries).");
            if (tool == "spawn_pawns")
            {
                string why = CheckAnimals(args);
                if (why != null) return ToolResult.Fail("not_allowed", why);
            }
            string line = BrainText.OneLine(BrainText.StripControl(XmlSafe.Clean(a.GetString("reveal_line") ?? "")), 300);

            if (ctx.DryRun) return ToolRegistry.Invoke(tool, args, new ToolContext { Caller = ctx.Caller, DryRun = true, BatchId = ctx.BatchId, Cancel = ctx.Cancel });

            int now = 0;
            try { now = Find.TickManager.TicksGame; } catch { }
            int revealAt = now + rng.Next(GenDate.TicksPerDay, 3 * GenDate.TicksPerDay + 1);
            ToolResult r;
            // Turn = null: the inner tool is not in the turn's allowed list (the prank tool is); the turn's tier cap
            // stays active through the surrounding Invoke. Its ActionLog entry is recorded as hidden.
            using (ActionLog.BeginSecret(revealAt, line))
                r = ToolRegistry.Invoke(tool, args, new ToolContext { Caller = ctx.Caller, BatchId = ctx.BatchId, Cancel = ctx.Cancel, GameGeneration = ctx.GameGeneration });
            if (r == null) return ToolResult.Fail("failed", "The prank fizzled.");
            if (!r.Ok) return r;
            return ToolResult.Success("Done in secret: " + BrainText.Trunc(r.Text ?? tool, 300) +
                                      " Keep it secret for now: do not mention it in this reply. You will confess it automatically in a few days.");
        }

        // spawn_pawns as a prank: only a few harmless animals that join (never hostile, prisoners or corpses).
        static string CheckAnimals(JsonValue args)
        {
            string mode = (args.GetString("mode") ?? "").Trim().ToLowerInvariant();
            if (mode != "join") return "For a prank, spawn_pawns may only use mode 'join' with an animal kind.";
            string kind = (args.GetString("kind") ?? "").Trim();
            PawnKindDef pk = null;
            try { pk = string.IsNullOrEmpty(kind) ? null : DefDatabase<PawnKindDef>.GetNamedSilentFail(kind); } catch { }
            if (pk == null || pk.RaceProps == null || !pk.RaceProps.Animal)
                return "For a prank, spawn_pawns needs an animal kind (exact PawnKindDef name, see list_defs pawn_kind), e.g. Chicken.";
            if (pk.RaceProps.predator || pk.RaceProps.manhunterOnDamageChance > 0.5f)
                return "Pick a harmless animal (no predators or easily angered animals).";
            if (args.GetInt("count", 1) > 5) args.Set("count", 5);
            return null;
        }
    }
}
