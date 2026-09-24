using System;
using Verse;

namespace Rimling.Core
{
    // Clears session-only state (undo closures, pending plans) whenever the active Game object changes
    // (new game, load, back to main menu) so stale references to old maps/pawns are never used.
    [RimlingStartup(1)]
    public static class GameWatcher
    {
        static Game lastGame;
        public static event Action GameChanged;   // main thread

        public static void Init()
        {
            RimlingRuntime.OnUpdate += Check;
        }

        static void Check()
        {
            Game g = null;
            try { g = Current.Game; } catch { }
            if (ReferenceEquals(g, lastGame)) return;
            lastGame = g;
            try { ActionLog.Clear(); } catch { }
            try { PlanBroker.Clear(gameChanged: true); } catch { }
            try { GameChanged?.Invoke(); } catch (Exception e) { RLog.Exception("GameChanged", e); }
        }
    }
}
