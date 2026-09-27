using System;
using RimWorld.Planet;
using Verse;

namespace Rimling.Core
{
    public enum SignalKind
    {
        LetterReceived, ThreatArrived, PawnDied, ColonistDowned, MentalBreak, ResearchDone, TraderArrived,
        GameLoaded, NewGameStarted, PageOpened, RaidEnded, ColonistJoined, QuestOffered, Birthday, Other,
        // Round 2 (appended): context signals for help offers (IBrainService.OfferHelp) and the temporary autopilot.
        TradeOpened,            // the trade dialog opened (Target = the trader/caravan when known)
        CombatStarted,          // hostiles engaged on a player map (drafted colonists / raid fight begins)
        QuestAvailable,         // a new quest can be accepted (quest tab)
        CaravanFormingOpened    // the "form caravan" dialog opened
    }

    public sealed class GameSignal
    {
        public SignalKind Kind;
        public int Severity;        // 0 trivia, 1 notable, 2 important, 3 critical
        public string Text;         // short English description for the model
        public string DisplayText;  // optional localized player-facing label
        public GlobalTargetInfo Target = GlobalTargetInfo.Invalid;
        public float RealTime;
    }

    public static class RimlingEvents
    {
        public static event Action<GameSignal> Signal;   // main thread
        public static void Raise(GameSignal s)
        {
            if (s == null) return;
            s.RealTime = UnityEngine.Time.realtimeSinceStartup;
            try { Signal?.Invoke(s); } catch (Exception e) { RLog.Exception("signal " + s.Kind, e); }
        }
    }
}
