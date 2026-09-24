using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using Verse;
using Verse.Sound;
using static Rimling.Tools.Adventure.AdvUtil;

namespace Rimling.Tools.Adventure
{
    // list_quests, accept_quest, decline_quest: the Quests tab (MainTabWindow_Quests) as tools. Accepting follows the
    // tab's own path (QuestUtility.CanAcceptQuest, reward choice via QuestPart_Choice.Choose, accepter pawn, Quest.Accept);
    // declining is the tab's "dismiss" (the offer disappears from the list and simply expires).
    [RimlingToolProvider]
    public static class QuestTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "list_quests",
                Category = ReadCategory,
                Description = "List quests from the Quests tab: offers waiting for an answer (state 'available', with time left to accept) and quests already running " +
                              "('active'). Each has id, name, short description, challenge rating, rewards (per reward choice), whether it can be accepted right now " +
                              "and who could accept it. Use it when a quest offer arrives, when the player asks about quests, or before accept_quest/decline_quest.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("state", AdvSchema.Enum("available (offers, default) | active | all (both)", "available", "active", "all"))
                    .Prop("id", AdvSchema.Integer("Only this quest (full description)."))
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => ListQuests(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "accept_quest",
                Category = Category,
                Description = "Accept a quest offer from the Quests tab (like its Accept button). id from list_quests. If the quest offers several rewards, give reward " +
                              "(the choice number from list_quests). If someone must accept it (e.g. royal favor goes to them), give accepter or the only possible colonist " +
                              "is used. Accepting starts the quest (raids, visitors, deadlines…) and can't be undone, so only accept what the player wants.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("id", AdvSchema.Integer("Quest id from list_quests."), true)
                    .Prop("reward", AdvSchema.Integer("Reward choice number from list_quests (1 = first), needed when the quest offers several.", 1))
                    .Prop("accepter", AdvSchema.Ref("Colonist who accepts it (only when the quest needs one)"))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanAccept(a, out var plan); return PreviewOrProblem(err, () => AcceptPreview(plan)); },
                Execute = (ctx, a) => Accept(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "decline_quest",
                Category = Category,
                Description = "Decline a quest offer: dismisses it in the Quests tab (like the dismiss button), so it disappears from the offers and simply expires. " +
                              "Use it when the player doesn't want the quest. Only for offers that were not accepted yet. Can be undone while the offer is still open.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("id", AdvSchema.Integer("Quest id from list_quests."), true)
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = FindOffer(a, out var q); return PreviewOrProblem(err, () => Tx("PreviewDeclineQuest", QuestName(q))); },
                Execute = (ctx, a) => Decline(a)
            });
        }

        static string QuestName(Quest q)
        {
            try { return Strip(q.name); } catch { return "#" + q?.id; }
        }

        static QuestPart_Choice ChoicePart(Quest q)
        {
            try { return q.PartsListForReading.OfType<QuestPart_Choice>().FirstOrDefault(); } catch { return null; }
        }

        static bool Visible(Quest q) => q != null && !q.hidden && !q.hiddenInUI;

        // ---------------- list ----------------
        static ToolResult ListQuests(JsonValue a)
        {
            if (!RequireGame(out var fail)) return fail;
            var qm = Find.QuestManager;
            if (qm == null) return Unavailable("No quest manager (no game loaded).");
            string state = (a.GetString("state", "available") ?? "available").Trim().ToLowerInvariant();
            bool one = TryGetInt(a, "id", out int onlyId);

            var arr = JsonValue.NewArray();
            int used = 0, shown = 0, total = 0;
            var quests = qm.QuestsListForReading.Where(Visible).OrderBy(q => q.State == QuestState.NotYetAccepted ? 0 : 1).ThenBy(q => GameCompat.TicksUntilExpiry(q) < 0 ? int.MaxValue : GameCompat.TicksUntilExpiry(q)).ToList();
            foreach (var q in quests)
            {
                try
                {
                    var st = q.State;
                    if (one) { if (q.id != onlyId) continue; }
                    else
                    {
                        if (q.dismissed) continue;
                        if (st != QuestState.NotYetAccepted && st != QuestState.Ongoing) continue;
                        if (state == "available" && st != QuestState.NotYetAccepted) continue;
                        if (state == "active" && st != QuestState.Ongoing) continue;
                    }
                    total++;
                    if (AddWithBudget(arr, QuestJson(q, one), ref used)) shown++;
                }
                catch (Exception e) { LogOnce("list_quests", e); }
            }
            if (one && total == 0) return NotFound("No quest with id " + onlyId + " in the Quests tab.");
            var data = JsonValue.NewObject();
            data["quests"] = arr;
            if (shown < total) data.Set("truncated", "showing " + shown + " of " + total);
            return ToolResult.Success(total == 0 ? "No " + (state == "all" ? "" : state + " ") + "quests right now." :
                                      total + " quest(s)" + (shown < total ? " (" + shown + " shown)" : "") + ".", data);
        }

        static JsonValue QuestJson(Quest q, bool full)
        {
            var o = JsonValue.NewObject().Set("id", q.id).Set("name", QuestName(q));
            var st = q.State;
            o.Set("state", st == QuestState.NotYetAccepted ? "available" : st == QuestState.Ongoing ? "active" : st.ToString());
            if (q.dismissed) o.Set("dismissed", true);
            try { o.Set("description", Trunc(Strip(q.description.Resolve()), full ? 1500 : 260)); } catch { }
            if (q.challengeRating > 0) o.Set("challenge_rating", q.challengeRating);
            if (q.charity) o.Set("charity", true);
            if (st == QuestState.NotYetAccepted)
            {
                int left = GameCompat.TicksUntilExpiry(q);
                if (left > 0) o.Set("expires_in_hours", Math.Round(left / 2500.0, 1));
                AcceptanceReport rep = QuestUtility.CanAcceptQuest(q);   // bool before 1.6
                o.Set("can_accept", rep.Accepted);
                if (!rep.Accepted && !string.IsNullOrEmpty(rep.Reason)) o.Set("why_not", Strip(rep.Reason));
                if (q.RequiresAccepter)
                {
                    o.Set("needs_accepter", true);
                    var cands = AccepterCandidates(q).Take(12).Select(p => Label(p) + " (id " + p.thingIDNumber + ")").ToList();
                    o["possible_accepters"] = JsonValue.ArrayOf(cands);
                }
            }
            else if (st == QuestState.Ongoing && q.AccepterPawn != null) o.Set("accepted_by", Label(q.AccepterPawn));
            try
            {
                var factions = q.InvolvedFactions.Where(f => f != null && !f.IsPlayer).Select(f => Strip(f.Name)).Distinct().Take(6).ToList();
                if (factions.Count > 0) o["factions"] = JsonValue.ArrayOf(factions);
            }
            catch { }
            var choice = ChoicePart(q);
            if (choice != null && choice.choices != null && choice.choices.Count > 0)
            {
                var rewards = JsonValue.NewArray();
                for (int i = 0; i < choice.choices.Count; i++)
                {
                    var c = choice.choices[i];
                    var r = JsonValue.NewObject().Set("choice", i + 1);
                    float value = 0f;
                    var lines = new List<string>();
                    foreach (var rw in c.rewards)
                    {
                        if (rw == null) continue;
                        try { value += rw.TotalMarketValue; } catch { }
                        lines.Add(RewardText(rw));
                    }
                    r["rewards"] = JsonValue.ArrayOf(lines.Where(l => !string.IsNullOrEmpty(l)));
                    if (value > 0f) r.Set("total_value", Math.Round(value));
                    rewards.Add(r);
                }
                o["reward_choices"] = rewards;
            }
            return o;
        }

        static string RewardText(Reward rw)
        {
            try
            {
                switch (rw)
                {
                    case Reward_Items items:
                        return string.Join(", ", items.items.Where(t => t != null).Take(10).Select(t => t.stackCount > 1 ? t.stackCount + "x " + Strip(t.LabelNoCount) : Strip(t.LabelNoCount)));
                    case Reward_Pawn rp:
                        return rp.pawn != null ? "new member: " + Strip(rp.pawn.LabelShortCap) + (rp.pawn.RaceProps != null && !rp.pawn.RaceProps.Humanlike ? " (animal)" : "") : "a new member";
                    case Reward_Goodwill g:
                        return (g.amount >= 0 ? "+" : "") + g.amount + " goodwill with " + (g.faction != null ? Strip(g.faction.Name) : "?");
                    case Reward_RoyalFavor f:
                        return f.amount + " royal favor with " + (f.faction != null ? Strip(f.faction.Name) : "?");
                    default:
                        var name = rw.GetType().Name;
                        if (name.StartsWith("Reward_", StringComparison.Ordinal)) name = name.Substring(7);
                        float v = 0f;
                        try { v = rw.TotalMarketValue; } catch { }
                        return name + (v > 0f ? " (value " + Math.Round(v) + ")" : "");
                }
            }
            catch { return rw?.GetType().Name; }
        }

        static IEnumerable<Pawn> AccepterCandidates(Quest q)
        {
            List<Pawn> list;
            try { list = GameCompat.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists_NoSuspended.ToList(); }
            catch { yield break; }
            foreach (var p in list)
            {
                bool ok;
                try { ok = QuestUtility.CanPawnAcceptQuest(p, q); } catch { ok = false; }
                if (ok) yield return p;
            }
        }

        // ---------------- accept ----------------
        static ToolResult FindQuest(JsonValue a, out Quest quest)
        {
            quest = null;
            if (!RequireGame(out var fail)) return fail;
            if (!TryGetInt(a, "id", out int id)) return Invalid("id (the quest id from list_quests) is required.");
            quest = Find.QuestManager?.QuestsListForReading.FirstOrDefault(q => q != null && q.id == id && Visible(q));
            if (quest == null) return NotFound("No quest with id " + id + " in the Quests tab. Call list_quests.");
            return null;
        }

        static ToolResult FindOffer(JsonValue a, out Quest quest)
        {
            var err = FindQuest(a, out quest);
            if (err != null) return err;
            if (quest.State != QuestState.NotYetAccepted)
                return Invalid("'" + QuestName(quest) + "' is not an open offer (state: " + quest.State + ").");
            return null;
        }

        sealed class AcceptPlan
        {
            public Quest quest;
            public QuestPart_Choice choicePart;
            public QuestPart_Choice.Choice choice;
            public int choiceNumber;
            public bool needsAccepter;
            public Pawn accepter;
        }

        static ToolResult PlanAccept(JsonValue a, out AcceptPlan plan)
        {
            plan = new AcceptPlan();
            var err = FindOffer(a, out var q);
            if (err != null) return err;
            plan.quest = q;
            AcceptanceReport rep = QuestUtility.CanAcceptQuest(q);   // bool before 1.6
            if (!rep.Accepted) return Invalid("The quest can't be accepted right now" + (string.IsNullOrEmpty(rep.Reason) ? "." : ": " + Strip(rep.Reason)));

            plan.choicePart = ChoicePart(q);
            var parts = q.PartsListForReading.ToList();
            if (plan.choicePart != null && plan.choicePart.choices != null && plan.choicePart.choices.Count > 0)
            {
                var choices = plan.choicePart.choices;
                if (choices.Count == 1) plan.choiceNumber = 1;
                else if (!TryGetInt(a, "reward", out plan.choiceNumber))
                    return Invalid("'" + QuestName(q) + "' offers " + choices.Count + " rewards; give reward (1-" + choices.Count + ") as listed by list_quests.");
                if (plan.choiceNumber < 1 || plan.choiceNumber > choices.Count) return Invalid("reward must be 1-" + choices.Count + ".");
                plan.choice = choices[plan.choiceNumber - 1];
                // Like the Quests tab: parts that only belong to other choices don't count for "needs an accepter".
                for (int i = 0; i < choices.Count; i++)
                {
                    if (i == plan.choiceNumber - 1) continue;
                    foreach (var part in choices[i].questParts)
                        if (!plan.choice.questParts.Contains(part)) parts.Remove(part);
                }
            }
            plan.needsAccepter = parts.Any(p => p != null && p.RequiresAccepter);
            var cands = plan.needsAccepter ? AccepterCandidates(q).ToList() : new List<Pawn>();
            if (plan.needsAccepter)
            {
                if (cands.Count == 0) return Invalid("Nobody in the colony can accept '" + QuestName(q) + "' right now.");
                var accArg = a["accepter"];
                if (Str(accArg) != null)
                {
                    string raw = Str(accArg);
                    Pawn hit = null;
                    if (AdvRefs.TryParseId(accArg, out int pid, out _)) hit = cands.FirstOrDefault(p => p.thingIDNumber == pid);
                    else
                    {
                        var hits = MatchByNames(cands, raw, AdvRefs.PawnNames);
                        if (hits.Count > 1) return Invalid("Several colonists match '" + raw + "': " + string.Join(", ", hits.Select(p => Label(p) + " (id " + p.thingIDNumber + ")")) + ".");
                        hit = hits.FirstOrDefault();
                    }
                    if (hit == null) return Invalid("'" + raw + "' can't accept this quest. Possible: " + string.Join(", ", cands.Take(10).Select(p => Label(p) + " (id " + p.thingIDNumber + ")")) + ".");
                    plan.accepter = hit;
                }
                else if (cands.Count == 1) plan.accepter = cands[0];
                else return Invalid("'" + QuestName(q) + "' needs a colonist who accepts it (the rewards may go to them). Give accepter, one of: " +
                                    string.Join(", ", cands.Take(10).Select(p => Label(p) + " (id " + p.thingIDNumber + ")")) + ".");
            }
            return null;
        }

        static string ChoiceText(QuestPart_Choice.Choice c)
        {
            if (c == null) return null;
            var lines = c.rewards.Where(r => r != null).Select(RewardText).Where(s => !string.IsNullOrEmpty(s)).ToList();
            return lines.Count == 0 ? null : JoinLimited(lines, 3);
        }

        static string AcceptPreview(AcceptPlan plan)
        {
            string reward = plan.choicePart != null && plan.choicePart.choices.Count > 1 ? ChoiceText(plan.choice) : null;
            var s = reward != null ? Tx("PreviewAcceptQuestReward", QuestName(plan.quest), reward) : Tx("PreviewAcceptQuest", QuestName(plan.quest));
            if (plan.accepter != null) s += " " + Tx("PreviewAcceptQuestBy", Label(plan.accepter));
            return s;
        }

        static ToolResult Accept(JsonValue a)
        {
            var err = PlanAccept(a, out var plan);
            if (err != null) return err;
            var q = plan.quest;
            if (plan.choicePart != null && plan.choice != null && plan.choicePart.choices.Count > 1) plan.choicePart.Choose(plan.choice);
            q.Accept(plan.needsAccepter ? plan.accepter : null);
            q.dismissed = false;
            try { SoundDefOf.Quest_Accepted.PlayOneShotOnCamera(); } catch { }
            if (q.State != QuestState.Ongoing) return ToolResult.Fail("failed", "The game did not accept '" + QuestName(q) + "' (state: " + q.State + ").");
            string reward = ChoiceText(plan.choice);
            return ToolResult.Success("Accepted the quest '" + QuestName(q) + "'" + (reward != null ? " (reward: " + reward + ")" : "") +
                                      (plan.accepter != null ? ", accepted by " + Label(plan.accepter) : "") + ". This can't be undone.")
                .WithChange(Tx("ChangeAcceptQuest", QuestName(q)));
        }

        // ---------------- decline ----------------
        static ToolResult Decline(JsonValue a)
        {
            var err = FindOffer(a, out var q);
            if (err != null) return err;
            if (q.dismissed) return ToolResult.Success("'" + QuestName(q) + "' was already dismissed.");
            var subs = new List<Quest>();
            try { subs = q.GetSubquests(null).Where(s => s != null && !s.dismissed).ToList(); } catch { }
            q.dismissed = true;
            foreach (var s in subs) s.dismissed = true;
            var r = ToolResult.Success("Dismissed the quest offer '" + QuestName(q) + "'. It will expire on its own.")
                .WithChange(Tx("ChangeDeclineQuest", QuestName(q)));
            r.WithUndo(() =>
            {
                if (q.State != QuestState.NotYetAccepted) return;
                q.dismissed = false;
                foreach (var s in subs) if (s != null) s.dismissed = false;
            }, Tx("UndoDeclineQuest"));
            return r;
        }
    }
}
