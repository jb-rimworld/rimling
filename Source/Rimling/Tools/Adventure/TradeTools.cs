using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Rimling.Core;
using RimWorld;
using UnityEngine;
using Verse;
using static Rimling.Tools.Adventure.AdvUtil;

namespace Rimling.Tools.Adventure
{
    // get_trade, propose_trade, reset_trade: work on the OPEN vanilla trade window (Dialog_Trade / TradeSession).
    // propose_trade only fills in the amounts, exactly like clicking the arrows; the player still presses Accept in
    // the trade window, so nothing is traded by Rimling itself.
    [RimlingToolProvider]
    public static class TradeTools
    {
        const string NoTradeText = "No trade window is open. These tools only work while the player has a trade window open " +
                                   "(a trader visiting the colony, a trade ship via the comms console, or a caravan at a settlement). Ask them to open one first.";

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "get_trade",
                Category = ReadCategory,
                Description = "Read the trade window that is open right now: trader, negotiator, both sides' silver, and the rows (id, item, how many the colony / the trader has, " +
                              "buy price per unit, sell price per unit, amount already set: +buy / -sell). Use it before propose_trade whenever the player is trading or asks " +
                              "what to buy/sell. Only works while a trade window is open. Use filter/side to narrow long lists.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("filter", AdvSchema.String("Only rows whose item name or defName contains this text (optional)."))
                    .Prop("side", AdvSchema.Enum("all (default) | buy = things the trader has | sell = things the colony has | deal = rows with an amount set", "all", "buy", "sell", "deal"))
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => GetTrade(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "propose_trade",
                Category = Category,
                Description = "Fill in amounts in the OPEN trade window (does NOT trade: the player reviews it and presses Accept in the window themselves). " +
                              "Use it when the player asks you to suggest or prepare a trade, or accepted your offer to help with trading. items: [{id | def | label, count}] with " +
                              "count > 0 = buy that many, count < 0 = sell that many, 0 = clear the row. Rows by id (from get_trade) are exact; def/label fill matching rows " +
                              "(buys cheapest first, sells lowest value first) and replace their previous amount. Silver is balanced automatically by the game; " +
                              "balance=true also lowers your amounts until the colony can afford the deal and the trader can pay. clear_others=true first sets every other row to 0. " +
                              "In gift mode only negative counts (give) work. Can be undone.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("items", AdvSchema.Array(AdvSchema.Object()
                        .Prop("id", AdvSchema.Integer("Row id from get_trade (exact row)."))
                        .Prop("def", AdvSchema.String("Item defName, e.g. Steel (alternative to id)."))
                        .Prop("label", AdvSchema.String("Item name as shown in the window (alternative to id/def)."))
                        .Prop("count", AdvSchema.Integer("+N = buy N, -N = sell N, 0 = clear."), true)
                        .Build(), "Rows to set.", 60), true)
                    .Prop("balance", AdvSchema.Boolean("Lower the amounts you set until the colony can afford it and the trader has enough silver (default false)."))
                    .Prop("clear_others", AdvSchema.Boolean("Set all other rows to 0 first (default false)."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = Plan(a, out var plan); return PreviewOrProblem(err, () => PreviewText(plan)); },
                Execute = (ctx, a) => Propose(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "reset_trade",
                Category = Category,
                Description = "Set every amount in the OPEN trade window back to 0 (like the window's Reset button). Use it when the player wants to start the trade over " +
                              "or rejects your proposal. Nothing is traded. Can be undone.",
                ParametersSchema = AdvSchema.Object().ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => PreviewOrProblem(Session(out _, out _), () => Tx("PreviewTradeReset")),
                Execute = (ctx, a) => Reset()
            });
        }

        // ---------------- session ----------------
        static ToolResult Session(out Dialog_Trade dialog, out TradeDeal deal)
        {
            dialog = null;
            deal = null;
            if (!RequireGame(out var fail)) return fail;
            try { dialog = Find.WindowStack?.WindowOfType<Dialog_Trade>(); } catch { dialog = null; }
            if (dialog == null || !TradeSession.Active || TradeSession.deal == null || TradeSession.playerNegotiator == null) return Unavailable(NoTradeText);
            deal = TradeSession.deal;
            return null;
        }

        static MethodInfo countChanged;
        // The dialog caches mass/food numbers for caravan trades; tell it the amounts changed (private in vanilla).
        static void NotifyDialog()
        {
            try
            {
                var dialog = Find.WindowStack?.WindowOfType<Dialog_Trade>();
                if (dialog == null) return;
                if (countChanged == null) countChanged = typeof(Dialog_Trade).GetMethod("CountToTransferChanged", BindingFlags.Instance | BindingFlags.NonPublic);
                countChanged?.Invoke(dialog, null);
            }
            catch (Exception e) { LogOnce("trade notify", e); }
        }

        static bool Gift => TradeSession.giftMode;
        static bool Favor => TradeSession.TradeCurrency == TradeCurrency.Favor;
        static string CurrencyWord => Favor ? "royal favor" : "silver";

        // +N = the colony receives N (buy), -N = the colony gives N (sell / gift). Independent of the row's direction.
        static int Amount(Tradeable t) => t.CountToTransferToSource;
        static int RawFor(Tradeable t, int amount) => t.PositiveCountDirection == TransferablePositiveCountDirection.Source ? amount : -amount;

        static bool IsCurrencyRow(Tradeable t)
        {
            try { return t.IsCurrency || t.IsFavor; } catch { return false; }
        }

        static string RowLabel(Tradeable t)
        {
            try { return Strip(t.LabelCap); } catch { try { return t.ThingDef?.label ?? "?"; } catch { return "?"; } }
        }

        static float Price(Tradeable t, TradeAction action)
        {
            try { return t.GetPriceFor(action); } catch { return 0f; }
        }

        // Why this row can't take an amount (null = it can).
        static string Blocked(Tradeable t)
        {
            if (!t.Interactive) return RowLabel(t) + " is set automatically by the game (currency).";
            if (!t.TraderWillTrade) return "The trader won't trade " + RowLabel(t) + ".";
            try
            {
                if (ModsConfig.IdeologyActive && TransferableUIUtility.TradeIsPlayerSellingToSlavery(t, TradeSession.trader.Faction) &&
                    !new HistoryEvent(HistoryEventDefOf.SoldSlave, TradeSession.playerNegotiator.Named(HistoryEventArgsNames.Doer)).DoerWillingToDo())
                    return TradeSession.playerNegotiator.LabelShort + " refuses to sell people into slavery (ideoligion).";
            }
            catch { }
            return null;
        }

        // ---------------- get_trade ----------------
        static ToolResult GetTrade(JsonValue a)
        {
            var err = Session(out _, out var deal);
            if (err != null) return err;
            try { deal.UpdateCurrencyCount(); } catch { }
            string filter = a.GetString("filter", null)?.Trim();
            string side = (a.GetString("side", "all") ?? "all").Trim().ToLowerInvariant();

            var trader = TradeSession.trader;
            var neg = TradeSession.playerNegotiator;
            var info = JsonValue.NewObject();
            try { info.Set("trader", Strip(trader.TraderName)); } catch { }
            try { if (trader.TraderKind != null) info.Set("trader_kind", Strip(trader.TraderKind.LabelCap.Resolve())); } catch { }
            try { if (trader.Faction != null) info.Set("faction", Strip(trader.Faction.Name)); } catch { }
            info.Set("currency", TradeSession.TradeCurrency == TradeCurrency.Favor ? "royal_favor" : "silver");
            info.Set("gift_mode", Gift);
            info.Set("negotiator", Label(neg) + " (id " + neg.thingIDNumber + ")");
            try { var social = neg.skills?.GetSkill(SkillDefOf.Social); if (social != null) info.Set("negotiator_social", social.Level); } catch { }

            var cur = deal.CurrencyTradeable;
            if (cur != null)
            {
                info.Set("colony_currency", cur.CountHeldBy(Transactor.Colony));
                info.Set("trader_currency", cur.CountHeldBy(Transactor.Trader));
                AddBalance(info, cur);
            }

            var rows = JsonValue.NewArray();
            int used = 0, shown = 0, matching = 0;
            var all = deal.AllTradeables;
            var order = Enumerable.Range(0, all.Count).OrderByDescending(i => SafeAmount(all[i]) != 0).ThenBy(i => i).ToList();
            foreach (int i in order)
            {
                var t = all[i];
                if (t == null) continue;
                try
                {
                    if (IsCurrencyRow(t) && !t.Interactive) continue;
                    int colony = t.CountHeldBy(Transactor.Colony), traderHas = t.CountHeldBy(Transactor.Trader), amount = Amount(t);
                    if (side == "buy" && traderHas <= 0) continue;
                    if (side == "sell" && colony <= 0) continue;
                    if (side == "deal" && amount == 0) continue;
                    if (!string.IsNullOrEmpty(filter) && !RowNames(t).Any(n => n != null && n.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                    matching++;
                    if (!AddWithBudget(rows, RowJson(t, i), ref used, 7000)) continue;
                    shown++;
                }
                catch (Exception e) { LogOnce("get_trade row", e); }
            }
            info["rows"] = rows;
            if (shown < matching) info.Set("truncated", "showing " + shown + " of " + matching + " rows; use filter or side to see the rest");
            return ToolResult.Success("Trade with " + (info.GetString("trader") ?? "?") + ": " + matching + " matching rows" + (shown < matching ? " (" + shown + " shown)" : "") + "." +
                                      (Gift ? " Gift mode is on: you can only give things." : "") + " propose_trade fills in amounts; the player presses Accept.", info);
        }

        static int SafeAmount(Tradeable t) { try { return t == null ? 0 : Amount(t); } catch { return 0; } }

        static IEnumerable<string> RowNames(Tradeable t)
        {
            string label = null, def = null, defLabel = null;
            try { label = t.Label; } catch { }
            try { def = t.ThingDef?.defName; defLabel = t.ThingDef?.label; } catch { }
            yield return label;
            yield return def;
            yield return defLabel;
        }

        static JsonValue RowJson(Tradeable t, int index)
        {
            var o = JsonValue.NewObject().Set("id", index).Set("item", RowLabel(t));
            var def = t.ThingDef;
            if (def != null) o.Set("def", def.defName);
            Thing any = null;
            try { any = t.AnyThing; } catch { }
            if (any != null)
            {
                if (any.Stuff != null) o.Set("stuff", any.Stuff.defName);
                if (any.TryGetQuality(out var qc)) o.Set("quality", qc.ToString());
                if (any.def.useHitPoints && any.MaxHitPoints > 0 && any.HitPoints < any.MaxHitPoints) o.Set("hp_pct", Pct((float)any.HitPoints / any.MaxHitPoints));
                if (any is Pawn p) o.Set("kind", p.RaceProps.Humanlike ? "person" : (p.RaceProps.IsMechanoid ? "mech" : "animal"));
            }
            int colony = t.CountHeldBy(Transactor.Colony), trader = t.CountHeldBy(Transactor.Trader);
            o.Set("colony_has", colony).Set("trader_has", trader);
            if (!t.TraderWillTrade) o.Set("trader_will_trade", false);
            else if (!Gift)
            {
                if (trader > 0) o.Set("buy_price", Math.Round(Price(t, TradeAction.PlayerBuys), 2));
                if (colony > 0) o.Set("sell_price", Math.Round(Price(t, TradeAction.PlayerSells), 2));
            }
            int amount = Amount(t);
            if (amount != 0) o.Set("count", amount);
            var why = Blocked(t);
            if (why != null && t.TraderWillTrade) o.Set("locked", why);
            return o;
        }

        // net > 0: the colony pays; < 0: the colony receives.
        static void AddBalance(JsonValue o, Tradeable cur)
        {
            if (Gift) return;
            int colonyAfter = cur.CountPostDealFor(Transactor.Colony), traderAfter = cur.CountPostDealFor(Transactor.Trader);
            int colonyHas = cur.CountHeldBy(Transactor.Colony);
            int net = colonyHas - colonyAfter;
            if (net > 0) o.Set("you_pay", net);
            else if (net < 0) o.Set("you_receive", -net);
            if (colonyAfter < 0) o.Set("colony_short_by", -colonyAfter);
            if (traderAfter < 0) o.Set("trader_short_by", -traderAfter);
        }

        // ---------------- propose_trade: plan ----------------
        sealed class TradePlan
        {
            public TradeDeal deal;
            public readonly Dictionary<Tradeable, int> target = new Dictionary<Tradeable, int>();   // amount: +buy / -sell
            public readonly List<Tradeable> order = new List<Tradeable>();
            public readonly List<string> notes = new List<string>();
            public int colonyHas, traderHas, net;   // currency, after the plan
            public bool hasCurrency;
            public bool clearOthers;

            public void Set(Tradeable t, int amount)
            {
                if (!target.ContainsKey(t)) order.Add(t);
                target[t] = amount;
            }
        }

        static ToolResult Plan(JsonValue a, out TradePlan plan)
        {
            plan = new TradePlan();
            var err = Session(out _, out var deal);
            if (err != null) return err;
            plan.deal = deal;
            var items = Items(a["items"]);
            if (items.Count == 0) return Invalid("items must list at least one row: [{\"def\":\"Steel\",\"count\":50}] (+buy / -sell).");
            var all = deal.AllTradeables;
            plan.clearOthers = a.GetBool("clear_others");

            foreach (var it in items)
            {
                if (!it.IsObject) return Invalid("Each item must be an object like {\"def\":\"Steel\",\"count\":50}.");
                if (!TryGetInt(it, "count", out int count)) return Invalid("Each item needs count (+buy / -sell / 0).");
                if (Gift && count > 0) return Invalid("Gift mode is on: you can only give things (negative counts).");

                if (TryGetInt(it, "id", out int id))
                {
                    if (id < 0 || id >= all.Count || all[id] == null) return NotFound("No trade row with id " + id + ". Call get_trade for the current rows.");
                    var t = all[id];
                    var why = Blocked(t);
                    if (why != null) return Invalid(why);
                    int clamped = ClampAmount(t, count, out string note);
                    if (note != null) plan.notes.Add(note);
                    plan.Set(t, clamped);
                    continue;
                }

                string q = it.GetString("def", null) ?? it.GetString("label", null);
                if (string.IsNullOrEmpty(q)) return Invalid("Each item needs id, def or label.");
                var candidates = all.Where(t => t != null && !(IsCurrencyRow(t) && !t.Interactive)).ToList();
                var hits = MatchByNames(candidates, q.Trim(), RowNames);
                if (hits.Count == 0) return NotFound("Nothing called '" + q + "' in this trade window. Call get_trade (with filter) to see the rows.");
                var kinds = hits.Select(t => { try { return t.ThingDef?.defName ?? RowLabel(t); } catch { return "?"; } }).Distinct().ToList();
                if (kinds.Count > 1)
                    return Invalid("'" + q + "' matches different items: " + string.Join(", ", kinds.Take(8)) + (kinds.Count > 8 ? ", …" : "") + ". Use the defName or the row id from get_trade.");
                var usable = hits.Where(t => Blocked(t) == null).ToList();
                if (usable.Count == 0) return Invalid(Blocked(hits[0]));
                Allocate(plan, usable, count, q.Trim());
            }

            if (plan.clearOthers)
                foreach (var t in all)
                    if (t != null && !plan.target.ContainsKey(t) && SafeAmount(t) != 0 && t.Interactive) plan.Set(t, 0);

            ComputeBalance(plan);
            if (a.GetBool("balance") && !Gift) Balance(plan);
            return null;
        }

        static int ClampAmount(Tradeable t, int amount, out string note)
        {
            note = null;
            int raw = t.ClampAmount(RawFor(t, amount));
            int result = t.PositiveCountDirection == TransferablePositiveCountDirection.Source ? raw : -raw;
            if (result != amount)
                note = RowLabel(t) + ": only " + Math.Abs(result) + " possible (" + (amount > 0 ? "the trader has " + t.CountHeldBy(Transactor.Trader) : "the colony has " + t.CountHeldBy(Transactor.Colony)) + ").";
            return result;
        }

        // Spreads an amount over all rows of one item (quality/stuff variants); the rest of the group is set to 0.
        static void Allocate(TradePlan plan, List<Tradeable> group, int count, string what)
        {
            if (count == 0) { foreach (var t in group) plan.Set(t, 0); return; }
            bool buy = count > 0;
            var sorted = buy
                ? group.Where(t => t.CountHeldBy(Transactor.Trader) > 0).OrderBy(t => Price(t, TradeAction.PlayerBuys)).ToList()
                : group.Where(t => t.CountHeldBy(Transactor.Colony) > 0).OrderBy(t => Price(t, TradeAction.PlayerSells)).ToList();
            int remaining = Math.Abs(count);
            foreach (var t in group) plan.Set(t, 0);
            foreach (var t in sorted)
            {
                if (remaining <= 0) break;
                int max = buy ? t.CountHeldBy(Transactor.Trader) : t.CountHeldBy(Transactor.Colony);
                int take = Math.Min(max, remaining);
                int clamped = ClampAmount(t, buy ? take : -take, out _);
                plan.Set(t, clamped);
                remaining -= Math.Abs(clamped);
            }
            if (remaining > 0)
                plan.notes.Add(what + ": only " + (Math.Abs(count) - remaining) + " of " + Math.Abs(count) + " possible (" + (buy ? "the trader doesn't have more" : "the colony doesn't have more here") + ").");
        }

        static int AmountAfter(TradePlan plan, Tradeable t) => plan.target.TryGetValue(t, out int v) ? v : SafeAmount(t);

        // Net currency cost of the whole deal after the plan (positive = the colony pays), like TradeDeal.UpdateCurrencyCount.
        static void ComputeBalance(TradePlan plan)
        {
            var cur = plan.deal.CurrencyTradeable;
            plan.hasCurrency = cur != null && !Gift;
            if (!plan.hasCurrency) return;
            float cost = 0f;
            foreach (var t in plan.deal.AllTradeables)
            {
                if (t == null || IsCurrencyRow(t)) continue;
                int amt = AmountAfter(plan, t);
                if (amt > 0) cost += amt * Price(t, TradeAction.PlayerBuys);
                else if (amt < 0) cost += amt * Price(t, TradeAction.PlayerSells);
            }
            plan.net = Mathf.RoundToInt(cost);
            plan.colonyHas = cur.CountHeldBy(Transactor.Colony);
            plan.traderHas = cur.CountHeldBy(Transactor.Trader);
        }

        static void Balance(TradePlan plan)
        {
            if (!plan.hasCurrency) return;
            bool changed = false;
            for (int pass = 0; pass < 3; pass++)
            {
                bool progress = false;
                // The colony can't pay: lower the most expensive buys first.
                int deficit = plan.net - plan.colonyHas;
                foreach (var t in plan.order.Where(t => plan.target[t] > 0).OrderByDescending(t => Price(t, TradeAction.PlayerBuys)).ToList())
                {
                    if (deficit <= 0) break;
                    float price = Math.Max(0.01f, Price(t, TradeAction.PlayerBuys));
                    int cut = Math.Min(plan.target[t], Math.Max(1, (int)Math.Ceiling(deficit / price)));
                    plan.target[t] -= cut;
                    deficit -= Mathf.RoundToInt(cut * price);
                    progress = true;
                }
                ComputeBalance(plan);
                // The trader can't pay: lower the most valuable sells first.
                int traderShort = -plan.net - plan.traderHas;
                foreach (var t in plan.order.Where(t => plan.target[t] < 0).OrderByDescending(t => Price(t, TradeAction.PlayerSells)).ToList())
                {
                    if (traderShort <= 0) break;
                    float price = Math.Max(0.01f, Price(t, TradeAction.PlayerSells));
                    int cut = Math.Min(-plan.target[t], Math.Max(1, (int)Math.Ceiling(traderShort / price)));
                    plan.target[t] += cut;
                    traderShort -= Mathf.RoundToInt(cut * price);
                    progress = true;
                }
                ComputeBalance(plan);
                changed |= progress;
                if (!progress || (plan.net <= plan.colonyHas && -plan.net <= plan.traderHas)) break;
            }
            if (changed) plan.notes.Add("Amounts were lowered so the deal balances.");
        }

        static List<string> PlanLines(TradePlan plan, int sign)
        {
            var res = new List<string>();
            foreach (var t in plan.order)
            {
                int v = plan.target[t];
                if (sign > 0 && v > 0) res.Add(CountOf(v, RowLabel(t)));
                else if (sign < 0 && v < 0) res.Add(CountOf(-v, RowLabel(t)));
            }
            return res;
        }

        static string PreviewText(TradePlan plan)
        {
            var parts = new List<string>();
            var buys = PlanLines(plan, 1);
            var sells = PlanLines(plan, -1);
            if (buys.Count > 0) parts.Add(Tx("TradeBuy", JoinLimited(buys, 5)));
            if (sells.Count > 0) parts.Add(Tx(Gift ? "TradeGift" : "TradeSell", JoinLimited(sells, 5)));
            if (parts.Count == 0) parts.Add(Tx("TradeNothing"));
            var s = Tx("PreviewTrade", string.Join("; ", parts));
            if (plan.hasCurrency && plan.net != 0)
                s += " " + (plan.net > 0 ? Tx(Favor ? "TradeYouPayFavor" : "TradeYouPay", plan.net.ToString(CultureInfo.InvariantCulture))
                                         : Tx(Favor ? "TradeYouGetFavor" : "TradeYouGet", (-plan.net).ToString(CultureInfo.InvariantCulture)));
            return s;
        }

        // ---------------- propose_trade: apply ----------------
        static ToolResult Propose(JsonValue a)
        {
            var err = Plan(a, out var plan);
            if (err != null) return err;
            var deal = plan.deal;
            var old = new Dictionary<Tradeable, int>();
            var r = ToolResult.Success("");
            foreach (var t in plan.order)
            {
                int before = SafeAmount(t);
                int want = plan.target[t];
                if (before == want) continue;
                old[t] = t.CountToTransfer;
                t.ForceTo(t.ClampAmount(RawFor(t, want)));
                int now = Amount(t);
                if (now > 0) r.WithChange(Tx("ChangeTradeBuy", now.ToString(CultureInfo.InvariantCulture), RowLabel(t)));
                else if (now < 0) r.WithChange(Tx(Gift ? "ChangeTradeGift" : "ChangeTradeSell", (-now).ToString(CultureInfo.InvariantCulture), RowLabel(t)));
                else r.WithChange(Tx("ChangeTradeClear", RowLabel(t)));
            }
            try { deal.UpdateCurrencyCount(); } catch (Exception e) { LogOnce("trade currency", e); }
            NotifyDialog();

            var data = JsonValue.NewObject();
            var rows = JsonValue.NewArray();
            int used = 0;
            var all = deal.AllTradeables;
            foreach (var t in plan.order)
            {
                int idx = all.IndexOf(t);
                if (idx >= 0) AddWithBudget(rows, RowJson(t, idx), ref used, 6000);
            }
            data["rows"] = rows;
            var cur = deal.CurrencyTradeable;
            string money = "";
            if (cur != null && !Gift)
            {
                AddBalance(data, cur);
                int colonyAfter = cur.CountPostDealFor(Transactor.Colony), traderAfter = cur.CountPostDealFor(Transactor.Trader);
                int net = cur.CountHeldBy(Transactor.Colony) - colonyAfter;
                money = net > 0 ? " The colony pays " + net + " " + CurrencyWord + " (it has " + cur.CountHeldBy(Transactor.Colony) + ")." :
                        net < 0 ? " The colony receives " + (-net) + " " + CurrencyWord + " (the trader has " + cur.CountHeldBy(Transactor.Trader) + ")." : " The deal is even.";
                if (colonyAfter < 0) money += " WARNING: the colony is " + (-colonyAfter) + " " + CurrencyWord + " short; the player can't accept like this (use balance=true or sell more).";
                if (traderAfter < 0) money += " Note: the trader is " + (-traderAfter) + " " + CurrencyWord + " short; the player would give things without full payment.";
            }
            var buys = PlanLines(plan, 1);
            var sells = PlanLines(plan, -1);
            r.Text = (old.Count == 0 ? "Nothing changed in the trade window." : "Filled in the trade window: " +
                     (buys.Count > 0 ? "buy " + string.Join(", ", buys) : "") + (buys.Count > 0 && sells.Count > 0 ? "; " : "") +
                     (sells.Count > 0 ? (Gift ? "give " : "sell ") + string.Join(", ", sells) : "") + ".") + money +
                     (plan.notes.Count > 0 ? " " + string.Join(" ", plan.notes) : "") +
                     " Nothing is traded yet: the player checks the window and presses Accept.";
            r.Data = data;
            if (old.Count > 0)
            {
                r.WithUndo(() =>
                {
                    if (!TradeSession.Active || TradeSession.deal != deal) return;
                    foreach (var kv in old)
                        if (deal.AllTradeables.Contains(kv.Key)) kv.Key.ForceTo(kv.Key.ClampAmount(kv.Value));
                    try { deal.UpdateCurrencyCount(); } catch { }
                    NotifyDialog();
                }, Tx("UndoTrade"));
            }
            return r;
        }

        // ---------------- reset_trade ----------------
        static ToolResult Reset()
        {
            var err = Session(out _, out var deal);
            if (err != null) return err;
            var old = new Dictionary<Tradeable, int>();
            foreach (var t in deal.AllTradeables)
            {
                if (t == null) continue;
                try
                {
                    if (IsCurrencyRow(t) && !t.Interactive) continue;
                    if (t.CountToTransfer == 0) continue;
                    old[t] = t.CountToTransfer;
                    t.ForceTo(0);
                }
                catch (Exception e) { LogOnce("reset_trade", e); }
            }
            try { deal.UpdateCurrencyCount(); } catch { }
            NotifyDialog();
            if (old.Count == 0) return ToolResult.Success("The trade window had no amounts set; nothing changed.");
            var r = ToolResult.Success("Cleared " + old.Count + " rows in the trade window. Nothing was traded.")
                .WithChange(Tx("ChangeTradeReset", old.Count.ToString(CultureInfo.InvariantCulture)));
            r.WithUndo(() =>
            {
                if (!TradeSession.Active || TradeSession.deal != deal) return;
                foreach (var kv in old)
                    if (deal.AllTradeables.Contains(kv.Key)) kv.Key.ForceTo(kv.Key.ClampAmount(kv.Value));
                try { deal.UpdateCurrencyCount(); } catch { }
                NotifyDialog();
            }, Tx("UndoTrade"));
            return r;
        }
    }
}
