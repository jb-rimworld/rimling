using System;
using System.Collections.Generic;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Brain
{
    // "Requested autopilot": when a context signal suggests Rimling could help (trade window, caravan window, a new
    // quest, a fight begins), the creature shows an offer bubble with two buttons (ICreatureService.ShowOffer).
    // On "yes" a focused turn starts (trade: prefill a deal the player still confirms; caravan: prefill the packing;
    // quest: evaluate it) or, for a fight, the temporary autopilot takes command until the fight is over.
    // Gated by settings.offerHelpInTrade (trade + caravan), offerHelpInCombat and offerHelpInQuests, rate limited,
    // never while Rimling is busy with the player, and only when a brain is set up. MAIN THREAD (except NoteSituation).
    internal sealed class HelpOffers
    {
        const float GlobalGapSeconds = 90f;          // between two offers of any kind
        const float SameSituationSeconds = 1800f;    // the same trader / caravan map / quest / fight: once per 30 min
        const float OfferSeconds = 20f;

        readonly BrainService brain;
        readonly Dictionary<string, float> offeredAt = new Dictionary<string, float>();
        float lastOfferAt = -9999f;
        string openSituation;

        // Situation ids from the signal patches (they run right before the signal is raised).
        static readonly Dictionary<SignalKind, string> lastSituation = new Dictionary<SignalKind, string>();
        static readonly object gate = new object();

        public HelpOffers(BrainService brain) { this.brain = brain; }

        static float Now { get { try { return UnityEngine.Time.realtimeSinceStartup; } catch { return 0f; } } }

        // Any thread (Harmony patches).
        public static void NoteSituation(SignalKind kind, string situationId)
        {
            lock (gate) lastSituation[kind] = situationId;
        }

        static string SituationFor(GameSignal sig)
        {
            lock (gate) if (lastSituation.TryGetValue(sig.Kind, out var id) && !string.IsNullOrEmpty(id)) return id;
            string prefix = sig.Kind == SignalKind.TradeOpened ? "trade" : sig.Kind == SignalKind.CaravanFormingOpened ? "caravan"
                          : sig.Kind == SignalKind.QuestAvailable ? "quest" : sig.Kind == SignalKind.CombatStarted ? "combat" : sig.Kind.ToString();
            return prefix + ":" + (sig.Text ?? "");
        }

        public void Reset()
        {
            offeredAt.Clear();
            HideOpenOffer();
        }

        void HideOpenOffer()
        {
            if (openSituation == null) return;
            openSituation = null;
            try { RimlingServices.Creature?.HideOffer(); } catch (Exception e) { BrainLog.Exception("hide offer", e); }
        }

        // ---------- signals ----------

        public void OnSignal(GameSignal sig)
        {
            var s = RimlingMod.Settings;
            if (s == null || sig == null) return;
            switch (sig.Kind)
            {
                case SignalKind.TradeOpened:
                    if (!s.offerHelpInTrade) return;
                    brain.OfferHelp(SituationFor(sig), TradePrompt(sig.Text));
                    break;
                case SignalKind.CaravanFormingOpened:
                    if (!s.offerHelpInTrade) return;
                    brain.OfferHelp(SituationFor(sig), CaravanPrompt());
                    break;
                case SignalKind.QuestAvailable:
                    if (!s.offerHelpInQuests) return;
                    brain.OfferHelp(SituationFor(sig), QuestPrompt(sig.Text));
                    break;
                case SignalKind.CombatStarted:
                    if (!s.offerHelpInCombat) return;
                    if (brain.Modes.AutopilotRunning) return;   // the autopilot already handles the colony
                    brain.OfferHelp(SituationFor(sig), CombatGoal(sig.Text));
                    break;
            }
        }

        // ---------- IBrainService.OfferHelp ----------

        // situationId "trade:…", "caravan:…", "quest:…", "combat:…" (anything else: a generic question). prompt: English,
        // for the model (for "combat:" the goal of the temporary autopilot).
        public void Offer(string situationId, string prompt)
        {
            if (string.IsNullOrEmpty(situationId) || string.IsNullOrEmpty(prompt)) return;
            string skip = null;
            var creature = RimlingServices.Creature;
            float now = Now;
            if (creature == null) skip = "no creature";
            else if (!brain.Store.InGame) skip = "not in a game";
            else if (brain.Busy && brain.ActiveIsChat) skip = "player is chatting";   // never interrupt the player's own conversation
            else if (brain.HasOwnPlanPending || brain.CurrentPlan != null) skip = "an approval card is open";
            else if (now - lastOfferAt < GlobalGapSeconds) skip = "another offer was shown moments ago";
            else if (offeredAt.TryGetValue(situationId, out var at) && now - at < SameSituationSeconds) skip = "already offered for this situation";
            else if (!brain.HasBackend()) skip = "no brain set up";                    // an offer could not be kept
            else
            {
                bool visible = true;
                try { visible = creature.Visible; } catch { }
                if (!visible) skip = "creature hidden";
            }
            if (skip != null) { BrainLog.Debug("help offer '" + situationId + "' skipped: " + skip); return; }
            BrainLog.Debug("help offer '" + situationId + "' shown");

            string kind = KindOf(situationId);
            string question = Tr("Rimling.Brain.Offer." + kind);
            offeredAt[situationId] = now;
            lastOfferAt = now;
            if (offeredAt.Count > 200) offeredAt.Clear();
            openSituation = situationId;
            string id = situationId, p = prompt;
            try
            {
                creature.ShowOffer(question, Tr("Rimling.Brain.Offer.Yes"), Tr("Rimling.Brain.Offer.No"),
                    () => { if (openSituation == id) openSituation = null; Accept(id, p, question); },
                    () => { if (openSituation == id) openSituation = null; },
                    OfferSeconds);
                brain.Presenter.React(CreatureMood.Curious, 2f);
            }
            catch (Exception e) { BrainLog.Exception("show offer", e); openSituation = null; }
        }

        static string KindOf(string situationId)
        {
            int colon = situationId.IndexOf(':');
            string k = colon > 0 ? situationId.Substring(0, colon) : situationId;
            switch (k)
            {
                case "trade": return "Trade";
                case "caravan": return "Caravan";
                case "quest": return "Quest";
                case "combat": return "Combat";
                default: return "Generic";
            }
        }

        // MAIN THREAD (offer button).
        void Accept(string situationId, string prompt, string question)
        {
            try
            {
                string kind = KindOf(situationId);
                if (kind == "Combat")
                {
                    var s = RimlingMod.Settings;
                    float minutes = s != null ? Math.Max(s.TempAutopilotMinutesClamped, 5f) : 10f;
                    brain.StartTemporaryAutopilot(minutes, prompt, Tr("Rimling.Brain.TempAutopilot.CombatGoal"));
                    return;
                }
                if (kind == "Trade" && !WindowOpen<Dialog_Trade>()) { brain.Presenter.SystemEntry("Rimling.Brain.Offer.TooLate"); return; }
                if (kind == "Caravan" && !WindowOpen<Dialog_FormCaravan>()) { brain.Presenter.SystemEntry("Rimling.Brain.Offer.TooLate"); return; }
                brain.StartOfferTurn(prompt, question, kind);
            }
            catch (Exception e) { BrainLog.Exception("accept offer", e); }
        }

        static bool WindowOpen<T>() where T : Window
        {
            try { return Find.WindowStack != null && Find.WindowStack.IsOpen<T>(); } catch { return false; }
        }

        static string Tr(string key)
        {
            try { return key.Translate().Resolve(); } catch { return key; }
        }

        // ---------- prompts (English, for the model) ----------

        const string NoConfirm = " The player said yes to this, so these changes count as requested: do not set confirm on them.";

        static string TradePrompt(string signalText) =>
            "[OFFER ACCEPTED] " + BrainText.OneLine(signalText ?? "The trade window is open", 200) + ". The player accepted your offer to propose a trade. " +
            "Call get_trade to see both sides (row ids, counts, prices, silver or royal favor) and use the read tools for what the colony needs or has in " +
            "surplus, then prefill a sensible, fair deal in the open trade window with propose_trade (reset_trade clears it). Do NOT finish the trade: " +
            "the player reviews it and clicks accept." + NoConfirm +
            " Finally tell the player in 1-2 short sentences what you prefilled and why.";

        // form_caravan forms and sends a caravan itself; no tool fills in the open Form Caravan window. So the caravan
        // offer is advice only unless the player then explicitly asks Rimling to send the caravan.
        static string CaravanPrompt() =>
            "[OFFER ACCEPTED] The player is forming a caravan in the open Form Caravan window and accepted your offer to help pack it. Call " +
            "get_caravan_options to see the sendable colonists, animals and items and the nearby destinations. No tool can tick boxes in that window, " +
            "and form_caravan would form and send a caravan on its own, so do NOT call form_caravan unless the player explicitly asks you to send it. " +
            "Instead recommend in 2-4 short sentences whom and what to take (colonists, pack animals, food for the trip, medicine, trade goods), " +
            "so the player can pick it in the window.";

        static string QuestPrompt(string signalText) =>
            "[OFFER ACCEPTED] " + BrainText.OneLine(signalText ?? "A new quest is available", 200) + ". The player accepted your offer to look at it. " +
            "Read the quest with list_quests (rewards per choice, time left, who could accept it) and compare its rewards, risks and requirements with " +
            "the colony's strength. Advise the player in 2-3 short sentences whether to accept it. Use accept_quest or decline_quest only if the player " +
            "asks you to.";

        static string CombatGoal(string signalText) =>
            "Defend the colony in the current fight (" + BrainText.OneLine(signalText ?? "enemies attack", 160) + "): check get_combat_state, then " +
            "draft_all, position colonists in cover (take_cover, move_to, retreat_to), focus the most dangerous enemies (attack, set_fire_at_will), " +
            "pull back and rescue the wounded, and undraft_all when it is over. Call stop_temporary_autopilot once no hostiles remain.";
    }
}
