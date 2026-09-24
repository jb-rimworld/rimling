using System;
using Rimling.Core;

namespace Rimling.Creature
{
    // Entry point of the Creature module: creates the companion, registers RimlingServices.Creature
    // and hooks the per-frame update, game signals and scene changes.
    [RimlingStartup(70)]
    public static class CreatureModule
    {
        static CreatureController controller;

        public static void Init()
        {
            controller = new CreatureController();
            RimlingServices.Creature = controller;
            RimlingRuntime.OnUpdate += OnUpdate;
            RimlingEvents.Signal += OnSignal;
            GameWatcher.GameChanged += OnGameChanged;
        }

        public static void Shutdown()
        {
            RimlingRuntime.OnUpdate -= OnUpdate;
            RimlingEvents.Signal -= OnSignal;
            GameWatcher.GameChanged -= OnGameChanged;
            try { controller?.RemoveWindows(); } catch { }
        }

        static void OnUpdate()
        {
            try { controller?.Update(); }
            catch (Exception e) { CreatureLog.Error("update", e); }
        }

        static void OnSignal(GameSignal signal)
        {
            try { controller?.OnSignal(signal); }
            catch (Exception e) { CreatureLog.Error("signal", e); }
        }

        static void OnGameChanged()
        {
            try { controller?.OnGameChanged(); }
            catch (Exception e) { CreatureLog.Error("game changed", e); }
        }
    }
}
