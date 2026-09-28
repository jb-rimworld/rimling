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
        const int CalmTicksForRaidEnd = 600;
        static readonly System.Collections.Generic.Dictionary<int, float> lastThreatAt = new System.Collections.Generic.Dictionary<int, float>();
        static readonly System.Collections.Generic.HashSet<int> inFight = new System.Collections.Generic.HashSet<int>();
        static readonly System.Collections.Generic.Dictionary<int, System.Collections.Generic.HashSet<int>> knownThreats = new System.Collections.Generic.Dictionary<int, System.Collections.Generic.HashSet<int>>();
        static readonly System.Collections.Generic.Dictionary<int, System.Collections.Generic.HashSet<int>> incidentThreats = new System.Collections.Generic.Dictionary<int, System.Collections.Generic.HashSet<int>>();
        static readonly System.Collections.Generic.Dictionary<int, System.Collections.Generic.HashSet<int>> completedThreats = new System.Collections.Generic.Dictionary<int, System.Collections.Generic.HashSet<int>>();
        static readonly System.Collections.Generic.Dictionary<int, int> calmSinceTick = new System.Collections.Generic.Dictionary<int, int>();
        static readonly System.Collections.Generic.Dictionary<int, int> raidStartedTick = new System.Collections.Generic.Dictionary<int, int>();
        static readonly System.Collections.Generic.Dictionary<int, float> raidStartedReal = new System.Collections.Generic.Dictionary<int, float>();
        static readonly System.Collections.Generic.Dictionary<int, int> raidNumber = new System.Collections.Generic.Dictionary<int, int>();
        static readonly System.Collections.Generic.HashSet<string> escalationKeys = new System.Collections.Generic.HashSet<string>();
        static readonly System.Collections.Generic.HashSet<string> weaponRangeKeys = new System.Collections.Generic.HashSet<string>();
        static readonly System.Collections.Generic.HashSet<int> contactLogged = new System.Collections.Generic.HashSet<int>();
        sealed class HealthPoint { public int Tick; public float Value; }
        static readonly System.Collections.Generic.Dictionary<int, HealthPoint> healthWindow = new System.Collections.Generic.Dictionary<int, HealthPoint>();
        static Game seenGame;

        internal static void RefreshGame()
        {
            if (ReferenceEquals(Current.Game, seenGame)) return;
            seenGame = Current.Game; LastRaidEndReal = -9999f; DraftedAtRaidEnd.Clear(); lastThreatAt.Clear(); inFight.Clear(); knownThreats.Clear(); incidentThreats.Clear(); completedThreats.Clear();
            calmSinceTick.Clear(); raidStartedTick.Clear(); raidStartedReal.Clear(); raidNumber.Clear(); escalationKeys.Clear(); weaponRangeKeys.Clear(); contactLogged.Clear(); healthWindow.Clear();
        }

        static bool Prepared(Map map)
        {
            try { return CombatOrderGuard.CanAdvance(map, out _); } catch { return false; }
        }

        static float WeaponRange(Pawn p)
        {
            try { return p.equipment?.Primary?.def?.Verbs?.Max(v => v.range) ?? 1.9f; } catch { return 1.9f; }
        }

        static void RaiseEscalation(Map map, Pawn pawn, string key, string text)
        {
            string full = map.uniqueID + ":" + key;
            if (!escalationKeys.Add(full)) return;
            SignalRaiser.Raise(SignalKind.CombatStarted, 3, text, pawn != null ? new GlobalTargetInfo(pawn) : GlobalTargetInfo.Invalid);
            SessionLog.Write("combat_escalation", o => o.Set("map", map.uniqueID).Set("cause", key)
                .Set("pawn", pawn?.thingIDNumber ?? -1).Set("text", text));
        }

        static void InspectEscalations(Map map, System.Collections.Generic.List<Pawn> visible, System.Collections.Generic.IEnumerable<int> newlyVisible, bool allowRangeEscalation)
        {
            int tick = Find.TickManager?.TicksGame ?? 0;
            var colonists = map.mapPawns.FreeColonistsSpawned.Where(p => !p.Dead).ToList();
            bool prepared = Prepared(map);
            foreach (int id in newlyVisible)
            {
                var enemy = visible.FirstOrDefault(p => p.thingIDNumber == id);
                if (enemy == null) continue;
                bool inZone = (map.areaManager?.Home?[enemy.Position] ?? false) || colonists.Any(p => p.Position.DistanceTo(enemy.Position) <= 30f);
                if (inZone && !prepared) RaiseEscalation(map, enemy, "new_direction:" + id,
                    "A new dangerous attacker entered the defence zone while the response is not ready: " + enemy.LabelShort + ".");
            }
            foreach (var pawn in colonists)
            {
                float hp = pawn.health.summaryHealth.SummaryHealthPercent;
                if (!healthWindow.TryGetValue(pawn.thingIDNumber, out var sample) || tick - sample.Tick > 120)
                    healthWindow[pawn.thingIDNumber] = new HealthPoint { Tick = tick, Value = hp };
                else if (sample.Value - hp >= 0.10f)
                {
                    int bucket = (int)Math.Floor(hp * 10f);
                    RaiseEscalation(map, pawn, "health_loss:" + pawn.thingIDNumber + ":" + bucket,
                        pawn.LabelShort + " lost at least 10% health within 120 game ticks.");
                    healthWindow[pawn.thingIDNumber] = new HealthPoint { Tick = tick, Value = hp };
                }

                foreach (var enemy in visible.Where(e => e.Position.DistanceTo(pawn.Position) <= 2.5f && GenSight.LineOfSight(e.Position, pawn.Position, map)))
                {
                    bool protectedPawn = pawn.Drafted && pawn.equipment?.Primary != null && !pawn.WorkTagIsDisabled(WorkTags.Violent) &&
                        Rimling.Core.Compat.CombatExtendedAdapter.Ready(pawn);
                    bool doctor = !pawn.WorkTypeIsDisabled(WorkTypeDefOf.Doctor);
                    if (!protectedPawn || doctor && !pawn.Drafted)
                        RaiseEscalation(map, pawn, "melee_contact:" + pawn.thingIDNumber + ":" + enemy.thingIDNumber,
                            enemy.LabelShort + " reached unprotected " + pawn.LabelShort + (doctor ? " (doctor)" : "") + ".");
                }
            }

            // Crossing into an enemy's actual ranged-weapon envelope is a one-shot transition. It is an emergency
            // only when the current formation is not ready; a prepared firing line may let an expected approach run.
            string rangePrefix = map.uniqueID + ":";
            var currentRanges = new System.Collections.Generic.HashSet<string>();
            foreach (var enemy in visible)
            {
                float range = WeaponRange(enemy);
                if (range <= 2.5f) continue;
                foreach (var pawn in colonists.Where(p => !p.Downed && enemy.Position.DistanceTo(p.Position) <= range && GenSight.LineOfSight(enemy.Position, p.Position, map)))
                {
                    string transition = rangePrefix + enemy.thingIDNumber + ":" + pawn.thingIDNumber;
                    currentRanges.Add(transition);
                    if (weaponRangeKeys.Add(transition) && allowRangeEscalation && !prepared)
                        RaiseEscalation(map, pawn, "weapon_range:" + enemy.thingIDNumber + ":" + pawn.thingIDNumber,
                            pawn.LabelShort + " entered " + enemy.LabelShort + "'s weapon range without a ready formation.");
                }
            }
            foreach (var oldRange in weaponRangeKeys.Where(k => k.StartsWith(rangePrefix, StringComparison.Ordinal) && !currentRanges.Contains(k)).ToList())
            {
                weaponRangeKeys.Remove(oldRange);
                escalationKeys.Remove(map.uniqueID + ":weapon_range:" + oldRange.Substring(rangePrefix.Length));
            }

            if (!contactLogged.Contains(map.uniqueID))
            {
                foreach (var enemy in visible)
                {
                    var pawn = colonists.FirstOrDefault(p => GenSight.LineOfSight(enemy.Position, p.Position, map) &&
                        enemy.Position.DistanceTo(p.Position) <= Math.Max(2.5f, Math.Max(WeaponRange(enemy), WeaponRange(p))));
                    if (pawn == null) continue;
                    contactLogged.Add(map.uniqueID);
                    SessionLog.Write("combat_contact", o => o.Set("map", map.uniqueID).Set("raid", raidNumber.TryGetValue(map.uniqueID, out int n) ? n : 0)
                        .Set("enemy", enemy.thingIDNumber).Set("colonist", pawn.thingIDNumber).Set("distance", Math.Round(enemy.Position.DistanceTo(pawn.Position), 1)));
                    break;
                }
            }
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
                    int tick = Find.TickManager?.TicksGame ?? 0;
                    bool threat = GenHostility.AnyHostileActiveThreatTo(map, Faction.OfPlayer, out IAttackTarget first);
                    if (threat)
                    {
                        lastThreatAt[id] = now;
                        var visible = new System.Collections.Generic.HashSet<int>(map.mapPawns.AllPawnsSpawned.Where(p => !p.Dead && !p.Downed && !p.Position.Fogged(map) && p.HostileTo(Faction.OfPlayer) && GenHostility.IsActiveThreatToPlayer(p)).Select(p => p.thingIDNumber));
                        var newlyVisible = knownThreats.TryGetValue(id, out var old) ? visible.Except(old).ToArray() : visible.ToArray();
                        bool firstFight = inFight.Add(id);
                        if (firstFight)
                        {
                            int number = raidNumber.TryGetValue(id, out int prior) ? prior + 1 : 1;
                            raidNumber[id] = number; raidStartedTick[id] = tick; raidStartedReal[id] = now;
                            escalationKeys.RemoveWhere(k => k.StartsWith(id + ":", StringComparison.Ordinal));
                            contactLogged.Remove(id);
                            if (completedThreats.TryGetValue(id, out var completed) && visible.Any(completed.Contains))
                                SessionLog.Write("raid_end_revoked", o => o.Set("map", id).Set("raid", number - 1).Set("reason", "previous threat active again"));
                            incidentThreats[id] = new System.Collections.Generic.HashSet<int>(visible);
                            SessionLog.Write("raid_start", o => o.Set("map", id).Set("raid", number).Set("threatIds", JsonValue.ArrayOf(visible.Select(x => x.ToString()))));
                        }
                        else if (incidentThreats.TryGetValue(id, out var all)) all.UnionWith(visible);
                        knownThreats[id] = visible;
                        calmSinceTick.Remove(id);
                        if (firstFight)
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
                        InspectEscalations(map, map.mapPawns.AllPawnsSpawned.Where(p => visible.Contains(p.thingIDNumber)).ToList(),
                            firstFight ? new int[0] : newlyVisible, !firstFight);
                    }
                    else if (inFight.Contains(id))
                    {
                        if (!calmSinceTick.TryGetValue(id, out int calm)) { calm = tick; calmSinceTick[id] = calm; }
                        if (tick - calm < CalmTicksForRaidEnd) continue;
                        inFight.Remove(id); knownThreats.Remove(id); calmSinceTick.Remove(id); contactLogged.Remove(id);
                        if (incidentThreats.TryGetValue(id, out var endedIds)) completedThreats[id] = new System.Collections.Generic.HashSet<int>(endedIds);
                        int startTick = raidStartedTick.TryGetValue(id, out int st) ? st : tick;
                        float startReal = raidStartedReal.TryGetValue(id, out float sr) ? sr : now;
                        int number = raidNumber.TryGetValue(id, out int rn) ? rn : 0;
                        LastRaidEndReal = now;
                        try { foreach (var p in map.mapPawns.FreeColonistsSpawned) if (p.Drafted) DraftedAtRaidEnd.Add(p.thingIDNumber); } catch { }
                        SessionLog.Write("raid_end", o => o.Set("map", id).Set("raid", number).Set("quietTicks", CalmTicksForRaidEnd)
                            .Set("durationTicks", tick - startTick).Set("durationSeconds", Math.Round(now - startReal, 1))
                            .Set("threatIds", JsonValue.ArrayOf((endedIds ?? new System.Collections.Generic.HashSet<int>()).Select(x => x.ToString()))));
                    }
                }
            }
            catch (Exception e) { BrainLog.Exception("combat watch", e); }
        }

        public static float LastRaidEndReal = -9999f;
        // Colonists that were still drafted when the last home fight ended (auto-undraft only touches these, never later guards).
        public static readonly System.Collections.Generic.HashSet<int> DraftedAtRaidEnd = new System.Collections.Generic.HashSet<int>();
        // Any hostile active threat on any player map (home, encounter, quest or pocket map), not only the watched home maps.
        public static bool AnyThreatAnywhere()
        {
            try
            {
                if (AnyFight) return true;
                foreach (var m in Find.Maps)
                    if (m != null && m.mapPawns.AnyColonistSpawned && GenHostility.AnyHostileActiveThreatTo(m, Faction.OfPlayer, out _)) return true;
            }
            catch { }
            return false;
        }
        public static bool AnyFight { get { RefreshGame(); return inFight.Count > 0; } }
    }
}
