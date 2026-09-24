using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;
using Rimling.Core;

namespace Rimling.Tools.Cheats
{
    // offer_pact: a playful "deal" — Rimling proposes a boon now for a price later. Always shows a
    // PlanBroker card (regardless of Settings.confirmMode — a pact is an explicit choice by design).
    // On accept the boon runs immediately and the price is scheduled on GameComponent_RimlingPacts,
    // which fires it (respecting whatever tiers/permissions are in effect *then*) when it comes due.
    [RimlingToolProvider]
    public static class PactToolsProvider
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "offer_pact",
                Category = "cheat",
                Tier = ToolTier.Cheat,
                Scope = ToolScope.InGame,
                Mutates = true,
                Description = "Offer the player a playful deal: a boon now for a price later. Always shows the player an accept/decline card with your 'pitch' — " +
                              "write the pitch as an in-character offer, not a technical description. boon:{tool, args} runs immediately on accept. " +
                              "price:{tool, args, delay_days} is collected automatically after delay_days in-game days (respecting whatever permissions apply at that later time). " +
                              "Both 'tool' values must be names of other tools you can already call (e.g. a Cheat boon like give_items with a Cheat or Destructive price like inflict).",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                    "\"pitch\":{\"type\":\"string\",\"description\":\"in-character pitch shown to the player on the deal card\"}," +
                    "\"boon\":{\"type\":\"object\",\"properties\":{\"tool\":{\"type\":\"string\"},\"args\":{\"type\":\"object\"}},\"required\":[\"tool\"]}," +
                    "\"price\":{\"type\":\"object\",\"properties\":{\"tool\":{\"type\":\"string\"},\"args\":{\"type\":\"object\"},\"delay_days\":{\"type\":\"number\"}},\"required\":[\"tool\",\"delay_days\"]}" +
                    "},\"required\":[\"pitch\",\"boon\",\"price\"]}",
                Preview = (ctx, a) =>
                {
                    string pitch = a.GetString("pitch", "");
                    if (string.IsNullOrEmpty(pitch)) return "Rimling.Cheats.Preview.OfferPactFallback".Translate();
                    return pitch;
                },
                Execute = (ctx, a) =>
                {
                    var boon = a["boon"];
                    var price = a["price"];
                    string pitch = a.GetString("pitch", "") ?? "";
                    if (boon == null || !boon.IsObject || string.IsNullOrEmpty(boon.GetString("tool", null)))
                        return ToolResult.Fail("invalid_args", "boon.tool is required.");
                    if (price == null || !price.IsObject || string.IsNullOrEmpty(price.GetString("tool", null)))
                        return ToolResult.Fail("invalid_args", "price.tool is required.");

                    string boonTool = boon.GetString("tool", null);
                    string priceTool = price.GetString("tool", null);
                    if (ToolRegistry.Get(boonTool) == null) return ToolResult.Fail("not_found", "Unknown boon tool: " + boonTool);
                    if (ToolRegistry.Get(priceTool) == null) return ToolResult.Fail("not_found", "Unknown price tool: " + priceTool);
                    var boonArgs = boon["args"] ?? JsonValue.NewObject();
                    var priceArgs = price["args"] ?? JsonValue.NewObject();
                    double delayDays = Math.Max(0.05, Math.Min(60.0, price.GetDouble("delay_days", 1.0)));

                    string previewText = pitch;
                    if (string.IsNullOrEmpty(previewText)) previewText = "Rimling.Cheats.Preview.OfferPactFallback".Translate();
                    var calls = new List<PlannedCall> { new PlannedCall { Tool = "offer_pact", Args = a, Preview = previewText, Tier = ToolTier.Cheat } };

                    PlanBroker.Propose(calls, ctx.Caller, pitch, plan =>
                    {
                        if (plan == null || plan.Decision != true) return;
                        ToolResult boonResult = null;
                        try { boonResult = ToolRegistry.Invoke(boonTool, boonArgs, new ToolContext { Caller = ToolCaller.Brain }); }
                        catch (Exception e) { RLog.Exception("pact boon " + boonTool, e); }
                        if (boonResult == null || !boonResult.Ok)
                        {
                            // The boon didn't happen — never collect a price for a deal we didn't deliver on.
                            RLog.Warn("pact: boon '" + boonTool + "' failed (" + (boonResult?.Error ?? "exception") + "), price not scheduled.");
                            CheatCommon.Note("Rimling.Cheats.Msg.PactBoonFailed".Translate().Formatted(CheatCommon.Trunc(pitch, 60)));
                            return;
                        }
                        try { GameComponent_RimlingPacts.Get()?.Schedule(priceTool, priceArgs.ToJson(), delayDays, pitch); }
                        catch (Exception e) { RLog.Exception("pact schedule " + priceTool, e); }
                    });

                    return ToolResult.Success("Pact offered (\"" + CheatCommon.Trunc(pitch, 80) + "\") — waiting for the player's answer.");
                }
            });
        }
    }

    // Persisted (per save) schedule of pact "prices" still owed. Auto-discovered by RimWorld
    // (typeof(GameComponent).AllSubclassesNonAbstract()) — no manual registration needed.
    public class PactEntry : IExposable
    {
        public string id;
        public string tool;
        public string argsJson = "{}";
        public int dueTick;
        public string label = "";

        public void ExposeData()
        {
            Scribe_Values.Look(ref id, "id");
            Scribe_Values.Look(ref tool, "tool");
            Scribe_Values.Look(ref argsJson, "argsJson", "{}");
            Scribe_Values.Look(ref dueTick, "dueTick");
            Scribe_Values.Look(ref label, "label", "");
        }
    }

    public class GameComponent_RimlingPacts : GameComponent
    {
        public List<PactEntry> pending = new List<PactEntry>();
        static int seq;

        public GameComponent_RimlingPacts(Game game) { }

        public static GameComponent_RimlingPacts Get() => Current.Game?.GetComponent<GameComponent_RimlingPacts>();

        public void Schedule(string tool, string argsJson, double delayDays, string label)
        {
            int now = 0;
            try { now = Find.TickManager?.TicksGame ?? 0; } catch { }
            int due = now + Mathf.Max(2500, Mathf.RoundToInt((float)delayDays * 60000f));
            pending.Add(new PactEntry { id = "pact" + (++seq), tool = tool, argsJson = argsJson ?? "{}", dueTick = due, label = label ?? "" });
        }

        public override void GameComponentTick()
        {
            if (pending == null || pending.Count == 0) return;
            int now = Find.TickManager.TicksGame;
            if (now % 250 != 0) return; // pact delays are in-game days; no need to check every tick
            List<PactEntry> due = null;
            for (int i = 0; i < pending.Count; i++)
                if (pending[i].dueTick <= now) { due ??= new List<PactEntry>(); due.Add(pending[i]); }
            if (due == null) return;
            foreach (var e in due)
            {
                pending.Remove(e);
                try { FireOne(e); } catch (Exception ex) { RLog.Exception("pact fire " + e.tool, ex); }
            }
        }

        void FireOne(PactEntry e)
        {
            var def = ToolRegistry.Get(e.tool);
            if (def == null) { RLog.Warn("pact: tool '" + e.tool + "' no longer exists, skipping its price."); return; }
            var args = JsonValue.ParseOrNull(e.argsJson) ?? JsonValue.NewObject();
            var r = ToolRegistry.Invoke(e.tool, args, new ToolContext { Caller = ToolCaller.Schedule });
            if (r != null && r.Ok)
                CheatCommon.Note("Rimling.Cheats.Msg.PactPriceCollected".Translate().Formatted(string.IsNullOrEmpty(e.label) ? e.tool : CheatCommon.Trunc(e.label, 60)));
            else
                RLog.Warn("pact price '" + e.tool + "' could not fire: " + (r?.Error ?? "?"));
        }

        public override void ExposeData()
        {
            Scribe_Collections.Look(ref pending, "pending", LookMode.Deep);
            if (pending == null) pending = new List<PactEntry>();
        }
    }
}
