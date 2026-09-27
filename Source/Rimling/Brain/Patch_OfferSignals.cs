using System.Linq;
using System;
using HarmonyLib;
using Rimling.Core;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace Rimling.Brain
{
    // Context signals for help offers (HelpOffers) and the temporary autopilot. Nothing here may throw into RimWorld.

    // Trade window opened -> TradeOpened. Verified RW 1.6: Dialog_Trade.PostOpen() (public override); TradeSession.trader
    // (ITrader), TradeSession.giftMode (static bool) are set up in the constructor. Gift-only sessions are skipped.
    [HarmonyPatch(typeof(Dialog_Trade), nameof(Dialog_Trade.PostOpen))]
    internal static class Patch_TradeOpenedSignal
    {
        static void Postfix()
        {
            try
            {
                if (!SignalRaiser.Playing || !SignalRaiser.GameReady) return;
                var trader = TradeSession.trader;
                if (trader == null || TradeSession.giftMode) return;
                string name = null;
                try { name = trader.TraderName; } catch { }
                if (string.IsNullOrEmpty(name)) name = "a trader";
                string id = null;
                try { id = (trader as ILoadReferenceable)?.GetUniqueLoadID(); } catch { }
                GlobalTargetInfo target = GlobalTargetInfo.Invalid;
                try
                {
                    if (trader is Thing t) target = new GlobalTargetInfo(t);
                    else if (trader is WorldObject wo) target = new GlobalTargetInfo(wo);
                }
                catch { }
                HelpOffers.NoteSituation(SignalKind.TradeOpened, "trade:" + (id ?? name));
                SignalRaiser.Raise(SignalKind.TradeOpened, 1, "Trade window opened with " + BrainText.OneLine(name.StripTags(), 80), target);
            }
            catch (Exception e) { BrainLog.Exception("trade signal", e); }
        }
    }

    // "Form caravan" window opened -> CaravanFormingOpened. Verified RW 1.6: Dialog_FormCaravan.PostOpen() (public
    // override; runs again when the window comes back from route planning - HelpOffers dedupes by map), private
    // readonly Map map.
    [HarmonyPatch(typeof(Dialog_FormCaravan), nameof(Dialog_FormCaravan.PostOpen))]
    internal static class Patch_FormCaravanSignal
    {
        static AccessTools.FieldRef<Dialog_FormCaravan, Map> mapRef;

        static void Postfix(Dialog_FormCaravan __instance)
        {
            try
            {
                if (!SignalRaiser.Playing || !SignalRaiser.GameReady || __instance == null) return;
                Map map = null;
                try
                {
                    if (mapRef == null) mapRef = AccessTools.FieldRefAccess<Dialog_FormCaravan, Map>("map");
                    map = mapRef(__instance);
                }
                catch { map = null; }
                if (map == null) map = Find.CurrentMap;
                GlobalTargetInfo target = GlobalTargetInfo.Invalid;
                try { if (map?.Parent != null) target = new GlobalTargetInfo(map.Parent); } catch { }
                HelpOffers.NoteSituation(SignalKind.CaravanFormingOpened, "caravan:" + (map != null ? map.uniqueID.ToString() : "?"));
                SignalRaiser.Raise(SignalKind.CaravanFormingOpened, 1, "The form-caravan window is open", target);
            }
            catch (Exception e) { BrainLog.Exception("caravan signal", e); }
        }
    }

    // New quest offered -> QuestAvailable. Verified RW 1.6: public static void QuestUtility.SendLetterQuestAvailable(
    // Quest quest, string discoveryMethod = null) is how new quests are announced (incidents, comms, scanners, books);
    // Quest.initiallyAccepted / hidden / State / id / name.
    [HarmonyPatch(typeof(QuestUtility), nameof(QuestUtility.SendLetterQuestAvailable))]
    internal static class Patch_QuestAvailableSignal
    {
        static void Postfix(Quest quest)
        {
            try
            {
                if (quest == null || !SignalRaiser.Playing || !SignalRaiser.GameReady) return;
                if (quest.initiallyAccepted || quest.hidden || quest.State != QuestState.NotYetAccepted) return;
                string name = quest.name;
                try { name = string.IsNullOrEmpty(name) ? "a quest" : name.StripTags(); } catch { }
                HelpOffers.NoteSituation(SignalKind.QuestAvailable, "quest:" + quest.id);
                SignalRaiser.Raise(SignalKind.QuestAvailable, 1, "New quest available: " + BrainText.OneLine(name, 100) + " (quest id " + quest.id + ")", GlobalTargetInfo.Invalid);
            }
            catch (Exception e) { BrainLog.Exception("quest signal", e); }
        }
    }

    // A fight begins on one of the player's home maps -> CombatStarted: polled (MAIN THREAD, every ~2 s) with
    // GenHostility.AnyHostileActiveThreatToPlayer(map) (verified RW 1.6; ignores dormant pawns and hives). One signal
    // per fight: a map counts as calm again only after 3 s without an active threat.
    internal static class CombatWatcher
    {
        const float CalmSeconds = 3f;
        static readonly System.Collections.Generic.Dictionary<int, float> lastThreatAt = new System.Collections.Generic.Dictionary<int, float>();
        static readonly System.Collections.Generic.HashSet<int> inFight = new System.Collections.Generic.HashSet<int>();
        static readonly System.Collections.Generic.Dictionary<int, System.Collections.Generic.HashSet<int>> knownThreats = new System.Collections.Generic.Dictionary<int, System.Collections.Generic.HashSet<int>>();
        static Game seenGame;

        internal static void RefreshGame()
        {
            if (ReferenceEquals(Current.Game, seenGame)) return;
            seenGame = Current.Game; lastThreatAt.Clear(); inFight.Clear(); knownThreats.Clear();
        }

        public static void Poll()
        {
            try
            {
                if (!SignalRaiser.Playing || !SignalRaiser.GameReady || LongEventHandler.AnyEventNowOrWaiting) return;
                RefreshGame();
                var maps = Find.Maps;
                if (maps == null) return;
                float now = UnityEngine.Time.realtimeSinceStartup;
                for (int i = 0; i < maps.Count; i++)
                {
                    var map = maps[i];
                    if (map == null || !map.IsPlayerHome) continue;
                    int id = map.uniqueID;
                    bool threat = GenHostility.AnyHostileActiveThreatTo(map, Faction.OfPlayer, out IAttackTarget first);
                    if (threat)
                    {
                        lastThreatAt[id] = now;
                        var visible = new System.Collections.Generic.HashSet<int>(map.mapPawns.AllPawnsSpawned.Where(p => !p.Dead && !p.Downed && !p.Position.Fogged(map) && p.HostileTo(Faction.OfPlayer) && GenHostility.IsActiveThreatToPlayer(p)).Select(p => p.thingIDNumber));
                        bool added = knownThreats.TryGetValue(id, out var old) && visible.Except(old).Any();
                        knownThreats[id] = visible;
                        if (inFight.Add(id) || added)
                        {
                            string what = null;
                            try { what = first?.Thing?.LabelShort; } catch { }
                            string mapName = null;
                            try { mapName = map.Parent?.LabelCap; } catch { }
                            string text = "Enemies are attacking" + (string.IsNullOrEmpty(mapName) ? "" : " at " + BrainText.OneLine(mapName.StripTags(), 60)) +
                                          (string.IsNullOrEmpty(what) ? "" : " (e.g. " + BrainText.OneLine(what.StripTags(), 60) + ")");
                            GlobalTargetInfo target = GlobalTargetInfo.Invalid;
                            try { if (first?.Thing != null) target = new GlobalTargetInfo(first.Thing); } catch { }
                            HelpOffers.NoteSituation(SignalKind.CombatStarted, "combat:" + id + ":" + Find.TickManager.TicksGame / 2500);
                            SignalRaiser.Raise(SignalKind.CombatStarted, 1, text, target);
                        }
                    }
                    else if (inFight.Contains(id) && (!lastThreatAt.TryGetValue(id, out var t) || now - t > CalmSeconds))
                    {
                        inFight.Remove(id); knownThreats.Remove(id);
                    }
                }
            }
            catch (Exception e) { BrainLog.Exception("combat watch", e); }
        }

        public static bool AnyFight { get { RefreshGame(); return inFight.Count > 0; } }
    }
}
