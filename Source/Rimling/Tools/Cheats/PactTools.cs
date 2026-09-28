using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using RimWorld;
using UnityEngine;
using Verse;
using Rimling.Core;

namespace Rimling.Tools.Cheats
{
    // offer_pact: a playful "deal" — Rimling proposes a boon now for a price later. Always shows a PlanBroker card
    // (regardless of Settings.confirmMode — a pact is an explicit choice by design). The card shows the model's pitch
    // AND the real boon and price in plain words (the tools' own translated previews) plus when the price is due.
    // Boon and price must be pact-safe gameplay tools (CheatSafety.PactToolList) that the player's permissions allow
    // at offer time. On accept the boon runs immediately and the price is scheduled on GameComponent_RimlingPacts for
    // the same map; it is checked against the permissions again when it comes due.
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
                Description = "Offer the player a playful deal: a boon now for a price later. The player's accept/decline card shows your 'pitch' (write it in character) " +
                              "and, in plain words, exactly what the boon does and what the price does and when — so keep the pitch honest. " +
                              "boon:{tool, args} runs immediately on accept. price:{tool, args, delay_days} is collected automatically after delay_days in-game days, on the same map. " +
                              "Boon and price tools must be one of: " + string.Join(", ", CheatSafety.PactToolList) + ", and the player's permissions must already allow both " +
                              "(a harmful price that needs Destructive is refused while Destructive is off).",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                    "\"pitch\":{\"type\":\"string\",\"description\":\"in-character pitch shown to the player on the deal card\"}," +
                    "\"boon\":{\"type\":\"object\",\"properties\":{\"tool\":{\"type\":\"string\"},\"args\":{\"type\":\"object\"}},\"required\":[\"tool\"]}," +
                    "\"price\":{\"type\":\"object\",\"properties\":{\"tool\":{\"type\":\"string\"},\"args\":{\"type\":\"object\"},\"delay_days\":{\"type\":\"number\"}},\"required\":[\"tool\",\"delay_days\"]}" +
                    "},\"required\":[\"pitch\",\"boon\",\"price\"]}",
                Preview = (ctx, a) =>
                {
                    var offer = PactOffer.Build(a, ctx.Caller, out _, out var err);
                    if (offer == null) return PactOffer.PitchOf(a) + " (" + err + ")";
                    return offer.Pitch + "\n" + offer.BoonLine + "\n" + offer.PriceLine;
                },
                Execute = (ctx, a) =>
                {
                    var map = ctx.Map;
                    if (map == null) return ToolResult.Fail("unavailable", "No active map.");
                    var offer = PactOffer.Build(a, ctx.Caller, out var code, out var err);
                    if (offer == null) return ToolResult.Fail(code ?? "invalid_args", err);

                    int mapId = map.uniqueID;
                    var caller = ctx.Caller == ToolCaller.Schedule ? ToolCaller.Brain : ctx.Caller;
                    var calls = new List<PlannedCall>
                    {
                        new PlannedCall { Tool = offer.BoonTool, Args = offer.BoonArgs, Preview = offer.BoonLine, Tier = offer.BoonTier },
                        new PlannedCall { Tool = offer.PriceTool, Args = offer.PriceArgs, Preview = offer.PriceLine, Tier = offer.PriceTier }
                    };
                    PlanBroker.Propose(calls, caller, offer.Pitch, plan => Accept(plan, offer, mapId, caller), isOffer: true);

                    return ToolResult.Success("Pact offered (\"" + CheatCommon.Trunc(offer.Pitch, 80) + "\"): boon " + offer.BoonTool + " now, price " + offer.PriceTool +
                                              " in " + offer.DelayDays.ToString("0.##") + " days — waiting for the player's answer.");
                }
            });
        }

        // MAIN THREAD (plan card callback).
        static void Accept(PendingPlan plan, PactOffer offer, int mapId, ToolCaller caller)
        {
            if (plan == null || plan.Decision != true) return;
            string what = CheatCommon.Trunc(offer.Pitch, 60);
            var map = MapContext.Current;
            if (map == null || map.uniqueID != mapId)
            {
                CheatCommon.Note("Rimling.Cheats.Msg.PactWrongPlace".Translate().Formatted(what));
                return;
            }
            // Permissions may have changed while the card waited: never hand out a boon whose price can't be collected.
            if (!ToolRegistry.TierAllowed(offer.BoonTier, out _) || !ToolRegistry.TierAllowed(offer.PriceTier, out _))
            {
                CheatCommon.Note("Rimling.Cheats.Msg.PactNotAllowedNow".Translate().Formatted(what));
                return;
            }
            ToolResult boonResult = null;
            try { boonResult = ToolRegistry.Invoke(offer.BoonTool, offer.BoonArgs, new ToolContext { Caller = caller }); }
            catch (Exception e) { RLog.Exception("pact boon " + offer.BoonTool, e); }
            if (boonResult == null || !boonResult.Ok)
            {
                // The boon didn't happen — never collect a price for a deal we didn't deliver on.
                RLog.Warn("pact: boon '" + offer.BoonTool + "' failed (" + (boonResult?.Error ?? "exception") + "), price not scheduled.");
                CheatCommon.Note("Rimling.Cheats.Msg.PactBoonFailed".Translate().Formatted(what));
                return;
            }
            try { GameComponent_RimlingPacts.Get()?.Schedule(offer, mapId); }
            catch (Exception e) { RLog.Exception("pact schedule " + offer.PriceTool, e); }
        }
    }

    // A validated pact offer: both tools pact-safe, allowed now, their args resolvable, previews rendered.
    public sealed class PactOffer
    {
        public const double MinDelayDays = 0.05, MaxDelayDays = 60.0;

        public string Pitch;
        public string BoonTool, PriceTool;
        public JsonValue BoonArgs, PriceArgs;
        public ToolTier BoonTier, PriceTier;
        public string BoonPreview, PricePreview;
        public string BoonLine, PriceLine;
        public double DelayDays;
        public int DelayTicks;

        public static string PitchOf(JsonValue a)
        {
            string p = CleanPitch(a?.GetString("pitch", "") ?? "");
            return string.IsNullOrEmpty(p) ? "Rimling.Cheats.Preview.OfferPactFallback".Translate().ToString() : p;
        }

        // The pitch is model text: no rich-text tags (it could hide or recolour parts of the card), bounded length.
        static string CleanPitch(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            try { s = s.StripTags(); } catch { }
            s = s.Replace("<", "‹").Replace(">", "›").Trim();
            return CheatCommon.Trunc(s, 300);
        }

        public static int TicksFor(double delayDays) => Mathf.Max(2500, Mathf.RoundToInt((float)delayDays * 60000f));

        // null + code/error when the offer can't be made as asked (the model then gets the reason).
        public static PactOffer Build(JsonValue a, ToolCaller caller, out string code, out string error)
        {
            code = "invalid_args"; error = null;
            if (a == null) { error = "Missing arguments."; return null; }
            var price = a["price"];
            if (!Part(a["boon"], "boon", out var boonTool, out var boonArgs, out error)) return null;
            if (!Part(price, "price", out var priceTool, out var priceArgs, out error)) return null;
            if (!CheckTool(boonTool, "boon", boonArgs, out var boonTier, out code, out error)) return null;
            if (!CheckTool(priceTool, "price", priceArgs, out var priceTier, out code, out error)) return null;

            var boonPreview = DryRun(boonTool, boonArgs, caller, "boon", out code, out error);
            if (boonPreview == null) return null;
            var pricePreview = DryRun(priceTool, priceArgs, caller, "price", out code, out error);
            if (pricePreview == null) return null;

            double delay = Math.Max(MinDelayDays, Math.Min(MaxDelayDays, price.GetDouble("delay_days", 1.0)));
            int ticks = TicksFor(delay);
            string when;
            try { when = ticks.ToStringTicksToPeriod(allowSeconds: false); } catch { when = delay.ToString("0.#") + " d"; }

            code = null;
            return new PactOffer
            {
                Pitch = PitchOf(a),
                BoonTool = boonTool, BoonArgs = boonArgs, BoonTier = boonTier, BoonPreview = boonPreview,
                PriceTool = priceTool, PriceArgs = priceArgs, PriceTier = priceTier, PricePreview = pricePreview,
                BoonLine = "Rimling.Cheats.Pact.BoonLine".Translate().Formatted(boonPreview).ToString(),
                PriceLine = "Rimling.Cheats.Pact.PriceLine".Translate().Formatted(pricePreview, when).ToString(),
                DelayDays = delay,
                DelayTicks = ticks
            };
        }

        static bool Part(JsonValue part, string which, out string tool, out JsonValue args, out string error)
        {
            tool = null; args = null; error = null;
            if (part == null || !part.IsObject || string.IsNullOrWhiteSpace(part.GetString("tool", null)))
            {
                error = which + ".tool is required.";
                return false;
            }
            tool = part.GetString("tool", null).Trim();
            var raw = part["args"];
            if (raw == null || raw.IsNull) args = JsonValue.NewObject();
            else if (raw.IsObject) args = JsonValue.ParseOrNull(raw.ToJson());          // own copy, decoupled from the call
            else if (raw.IsString) args = JsonValue.ParseOrNull(raw.Str);                // some models send the object as a JSON string
            if (args == null || !args.IsObject) { error = which + ".args must be a JSON object."; return false; }
            return true;
        }

        static bool CheckTool(string tool, string which, JsonValue args, out ToolTier tier, out string code, out string error)
        {
            tier = ToolTier.Cheat; code = "invalid_args"; error = null;
            if (!CheatSafety.IsPactTool(tool))
            {
                error = "'" + tool + "' can't be a pact " + which + ". Allowed: " + string.Join(", ", CheatSafety.PactToolList) + ".";
                return false;
            }
            var def = ToolRegistry.Get(tool);
            if (def == null) { code = "not_found"; error = "Unknown " + which + " tool: " + tool + "."; return false; }
            if ((def.Scope & ToolRegistry.CurrentScope()) == 0) { code = "wrong_scope"; error = "The " + which + " tool " + tool + " can't be used on the current screen."; return false; }
            var eff = CheatSafety.EffectiveTier(tool, args, out var why);
            if (eff == null) { error = "The " + which + " can't work: " + why; return false; }
            tier = eff.Value;
            if (!ToolRegistry.TierAllowed(tier, out var why2))
            {
                code = "forbidden";
                error = "The " + which + " (" + tool + ") needs the '" + tier + "' permission, which the player hasn't allowed (" + why2 + "). Offer a different " + which + ".";
                return false;
            }
            return true;
        }

        static string DryRun(string tool, JsonValue args, ToolCaller caller, string which, out string code, out string error)
        {
            code = null; error = null;
            ToolResult r;
            try { r = ToolRegistry.Invoke(tool, args, new ToolContext { Caller = caller, DryRun = true }); }
            catch (Exception e) { r = ToolResult.Fail("failed", e.Message); }
            if (r == null || !r.Ok)
            {
                code = r?.Error ?? "failed";
                error = "The " + which + " can't be previewed: " + (r?.Text ?? "?");
                return null;
            }
            return string.IsNullOrEmpty(r.Text) ? ToolRegistry.DefaultPreview(ToolRegistry.Get(tool), args) : r.Text;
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
        public string label = "";          // the pitch (for notes)
        public string priceText = "";      // plain-language price, as shown on the card
        public int tier = (int)ToolTier.Cheat;   // permission the price needed when the deal was made
        public int mapId = -1;             // Map.uniqueID of the map the deal was made on
        public int attempts;
        public string seal = "";           // HMAC with this install's key (see PactSeal)

        internal bool verified;            // not saved: seal checked in this session

        public void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                // Model-provided text: strip characters XML cannot hold, or every later save would fail.
                tool = XmlSafe.Clean(tool); argsJson = XmlSafe.Clean(argsJson); label = XmlSafe.Clean(label); priceText = XmlSafe.Clean(priceText);
            }
            Scribe_Values.Look(ref id, "id");
            Scribe_Values.Look(ref tool, "tool");
            Scribe_Values.Look(ref argsJson, "argsJson", "{}");
            Scribe_Values.Look(ref dueTick, "dueTick");
            Scribe_Values.Look(ref label, "label", "");
            Scribe_Values.Look(ref priceText, "priceText", "");
            Scribe_Values.Look(ref tier, "tier", (int)ToolTier.Cheat);
            Scribe_Values.Look(ref mapId, "mapId", -1);
            Scribe_Values.Look(ref attempts, "attempts", 0);
            Scribe_Values.Look(ref seal, "seal", "");
        }
    }

    // Pact entries are signed with a random key stored in this install's config folder, so a save made elsewhere (a
    // downloaded or shared save) can't carry pre-armed tool calls that fire without the player ever seeing a card.
    internal static class PactSeal
    {
        static byte[] key;

        static byte[] Key()
        {
            if (key != null) return key;
            byte[] k = null;
            try
            {
                string dir = Path.Combine(GenFilePaths.ConfigFolderPath, "Rimling");
                string path = Path.Combine(dir, "pact.key");
                if (File.Exists(path))
                {
                    try { k = Convert.FromBase64String(File.ReadAllText(path).Trim()); } catch { k = null; }
                    if (k != null && k.Length < 32) k = null;
                }
                if (k == null)
                {
                    k = NewKey();
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(path, Convert.ToBase64String(k));
                }
            }
            catch (Exception e)
            {
                RLog.Warn("pact key could not be stored (" + e.Message + "); pacts made now are only honoured until the game restarts.");
                if (k == null) k = NewKey();
            }
            return key = k;
        }

        static byte[] NewKey()
        {
            var k = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(k);
            return k;
        }

        public static string Compute(PactEntry e)
        {
            string payload = string.Join("\u001f", new[]
            {
                e.id ?? "", e.tool ?? "", e.argsJson ?? "", e.dueTick.ToString(), e.tier.ToString(), e.mapId.ToString(), e.label ?? "", e.priceText ?? ""
            });
            using (var h = new HMACSHA256(Key())) return Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes(payload)));
        }

        public static void Seal(PactEntry e) { e.seal = Compute(e); e.verified = true; }

        public static bool Verify(PactEntry e)
        {
            if (e == null || string.IsNullOrEmpty(e.seal)) return false;
            string expected = Compute(e);
            if (expected.Length != e.seal.Length) return false;
            int diff = 0;
            for (int i = 0; i < expected.Length; i++) diff |= expected[i] ^ e.seal[i];
            return diff == 0;
        }
    }

    public class GameComponent_RimlingPacts : GameComponent
    {
        const int CheckInterval = 250;            // pact delays are in-game days; no need to check every tick
        const int RetryTicks = 30000;             // half a day between attempts when a price can't be collected yet
        const int MaxAttempts = 6;
        const int MaxOverdueTicks = 60 * 60000;   // waiting for the player to return to the pact's map: at most 60 days

        public List<PactEntry> pending = new List<PactEntry>();
        int nextId;

        public GameComponent_RimlingPacts(Game game) { }

        public static GameComponent_RimlingPacts Get() => Current.Game?.GetComponent<GameComponent_RimlingPacts>();

        // For UI: prices still owed (read-only view; use Cancel to forgive one).
        public IReadOnlyList<PactEntry> Pending => pending;

        // MAIN THREAD.
        public void Schedule(PactOffer offer, int mapId)
        {
            if (offer == null) return;
            int now = 0;
            try { now = Find.TickManager?.TicksGame ?? 0; } catch { }
            var e = new PactEntry
            {
                id = "pact" + now + "_" + (++nextId),
                tool = offer.PriceTool,
                argsJson = offer.PriceArgs?.ToJson() ?? "{}",
                dueTick = now + offer.DelayTicks,
                label = offer.Pitch ?? "",
                priceText = offer.PricePreview ?? "",
                tier = (int)offer.PriceTier,
                mapId = mapId
            };
            PactSeal.Seal(e);
            pending.Add(e);
        }

        // MAIN THREAD. The player forgives/cancels a pending price.
        public bool Cancel(string id)
        {
            var e = pending.FirstOrDefault(x => x != null && x.id == id);
            if (e == null) return false;
            pending.Remove(e);
            CheatCommon.Note("Rimling.Cheats.Msg.PactCancelled".Translate().Formatted(Describe(e)));
            return true;
        }

        public override void GameComponentTick()
        {
            if (pending == null || pending.Count == 0) return;
            int now = Find.TickManager.TicksGame;
            if (now % CheckInterval != 0) return;
            foreach (var e in pending.ToList())   // a price may itself change things; never iterate the live list
            {
                if (e == null) { pending.Remove(e); continue; }
                if (!e.verified)
                {
                    if (!PactSeal.Verify(e))
                    {
                        RLog.Warn("pact '" + e.id + "' (" + e.tool + ") was not made on this install; cancelled.");
                        Drop(e, "Rimling.Cheats.Msg.PactForeign");
                        continue;
                    }
                    e.verified = true;
                }
                if (e.dueTick > now) continue;
                try { Process(e, now); }
                catch (Exception ex) { RLog.Exception("pact fire " + e.tool, ex); Drop(e, "Rimling.Cheats.Msg.PactPriceWaived"); }
            }
        }

        void Process(PactEntry e, int now)
        {
            if (!CheatSafety.IsPactTool(e.tool) || ToolRegistry.Get(e.tool) == null)
            {
                RLog.Warn("pact: price tool '" + e.tool + "' is not available; forgiven.");
                Drop(e, "Rimling.Cheats.Msg.PactPriceWaived");
                return;
            }
            var map = Find.Maps?.FirstOrDefault(m => m != null && m.uniqueID == e.mapId);
            if (map == null) { Drop(e, "Rimling.Cheats.Msg.PactPlaceGone"); return; }
            // Cheat tools act on the map the player is looking at; the price belongs to the colony that made the
            // deal, so it waits until the player is back there.
            if (MapContext.Current != map)
            {
                if (now - e.dueTick > MaxOverdueTicks) Drop(e, "Rimling.Cheats.Msg.PactPriceWaived");
                return;
            }

            var args = JsonValue.ParseOrNull(e.argsJson);
            if (args == null || !args.IsObject) { Drop(e, "Rimling.Cheats.Msg.PactPriceWaived"); return; }
            var eff = CheatSafety.EffectiveTier(e.tool, args, out var why);
            if (eff == null) { RLog.Warn("pact price '" + e.tool + "' can't run: " + why); Drop(e, "Rimling.Cheats.Msg.PactPriceWaived"); return; }
            var need = (int)eff.Value > e.tier ? eff.Value : (ToolTier)Mathf.Clamp(e.tier, 0, (int)ToolTier.Destructive);
            if (!ToolRegistry.TierAllowed(need, out _)) { Drop(e, "Rimling.Cheats.Msg.PactPriceForbidden"); return; }

            var r = ToolRegistry.Invoke(e.tool, args, new ToolContext { Caller = ToolCaller.Schedule });
            if (r != null && r.Ok)
            {
                pending.Remove(e);
                CheatCommon.Note("Rimling.Cheats.Msg.PactPriceCollected".Translate().Formatted(Describe(e)));
                return;
            }
            string code = r?.Error ?? "failed";
            e.attempts++;
            if (code == "invalid_args" || code == "forbidden" || code == "not_allowed" || e.attempts >= MaxAttempts)
            {
                RLog.Warn("pact price '" + e.tool + "' could not be collected (" + code + ": " + (r?.Text ?? "?") + "); forgiven.");
                Drop(e, code == "forbidden" ? "Rimling.Cheats.Msg.PactPriceForbidden" : "Rimling.Cheats.Msg.PactPriceWaived");
                return;
            }
            // Probably temporary (nobody home, the incident can't fire right now …): try again later.
            e.dueTick = now + RetryTicks;
            PactSeal.Seal(e);
        }

        void Drop(PactEntry e, string noteKey)
        {
            pending.Remove(e);
            CheatCommon.Note(noteKey.Translate().Formatted(Describe(e)));
        }

        static string Describe(PactEntry e)
        {
            if (e == null) return "?";
            string s = !string.IsNullOrEmpty(e.label) ? CheatCommon.Trunc(e.label, 60)
                     : !string.IsNullOrEmpty(e.priceText) ? CheatCommon.Trunc(e.priceText, 80)
                     : (e.tool ?? "?");
            try { s = s.StripTags(); } catch { }
            return s;
        }

        public override void ExposeData()
        {
            Scribe_Collections.Look(ref pending, "pending", LookMode.Deep);
            Scribe_Values.Look(ref nextId, "nextId", 0);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (pending == null) pending = new List<PactEntry>();
                pending.RemoveAll(x => x == null);
            }
        }
    }
}
