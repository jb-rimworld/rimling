using System;
using Rimling.Core;

namespace Rimling.Brain
{
    // Entry point of the Brain module: registers RimlingServices.Brain and wires game/runtime events.
    [RimlingStartup(50)]
    public static class BrainModule
    {
        internal static BrainService Service { get; private set; }

        public static void Init()
        {
            if (Service != null) return;
            Service = new BrainService();
            RimlingServices.Brain = Service;
            RimlingRuntime.OnSlowUpdate += OnSlowUpdate;
            RimlingEvents.Signal += OnSignal;
            PlanBroker.Changed += OnPlanChanged;
            ActionLog.Changed += OnActionLogChanged;
            RLog.Debug("Brain ready.");
        }

        public static void Shutdown()
        {
            RimlingRuntime.OnSlowUpdate -= OnSlowUpdate;
            RimlingEvents.Signal -= OnSignal;
            PlanBroker.Changed -= OnPlanChanged;
            ActionLog.Changed -= OnActionLogChanged;
            try { Service?.Cancel(); } catch { }
        }

        static void OnSlowUpdate()
        {
            try { Service?.SlowUpdate(); } catch (Exception e) { BrainLog.Exception("slow update", e); }
        }

        static void OnSignal(GameSignal s)
        {
            try { Service?.OnSignal(s); } catch (Exception e) { BrainLog.Exception("signal", e); }
        }

        static void OnPlanChanged()
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(OnPlanChanged); return; }
            try { Service?.OnPlanChanged(); } catch (Exception e) { BrainLog.Exception("plan changed", e); }
        }

        static void OnActionLogChanged()
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(OnActionLogChanged); return; }
            try { Service?.OnActionLogChanged(); } catch (Exception e) { BrainLog.Exception("action log", e); }
        }
    }
}
