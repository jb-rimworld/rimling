using System;
using Rimling.Core;
using Verse;

namespace Rimling.Bridge
{
    // RimBridgeServer (RBS) integration as a SOFT dependency. Rimling loads and works without RBS;
    // when RBS is active we (1) register the UI fallback tools and (2) hide the TPS counter RBS force-enables
    // for every player at its startup (setting "hideBridgeTpsCounter", default on).
    [RimlingStartup(20)]
    public static class BridgeModule
    {
        // RBS finishes startup on the first main-menu frame (possibly minutes after our Init on big mod lists).
        const float EnforceSecondsAfterReady = 60f;   // keep the counter hidden this long after RBS became ready
        const float GiveUpSeconds = 1800f;            // stop polling if RBS never becomes ready

        static bool subscribed;
        static float startedAt = -1f;
        static float readyAt = -1f;
        static bool lastHideSetting;

        public static bool Present => RbsClient.Present;
        public static bool Ready => RbsClient.Present && RbsClient.Ready;

        public static void Init()
        {
            try
            {
                RbsClient.Detect();
                BridgeTools.Register();   // no-op if ToolsModule already registered it or RBS is absent
                if (!RbsClient.Present)
                {
                    RLog.Debug("RimBridgeServer not active: UI fallback tools disabled.");
                    return;
                }
                RLog.Msg("RimBridgeServer detected: UI fallback tools enabled.");
                lastHideSetting = RimlingMod.Settings?.hideBridgeTpsCounter ?? true;
                if (!subscribed) { RimlingRuntime.OnSlowUpdate += SlowUpdate; subscribed = true; }
            }
            catch (Exception e) { RLog.Exception("bridge init", e); }
        }

        public static void Shutdown()
        {
            if (subscribed) { RimlingRuntime.OnSlowUpdate -= SlowUpdate; subscribed = false; }
        }

        // MAIN THREAD, ~every 0.5 s. Cheap reflection check until RBS is ready, then a short enforcement window.
        static void SlowUpdate()
        {
            try
            {
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (startedAt < 0f) startedAt = now;
                var s = RimlingMod.Settings;
                bool hide = s == null || s.hideBridgeTpsCounter;

                if (readyAt < 0f)
                {
                    if (!RbsClient.Ready)
                    {
                        if (now - startedAt > GiveUpSeconds) { BridgeLog.Warn("never-ready", "RimBridgeServer did not become ready; stopped waiting for it."); Unsubscribe(); }
                        return;
                    }
                    readyAt = now;
                    RLog.Debug("RimBridgeServer is ready.");
                }

#if RW16
                if (hide && now - readyAt <= EnforceSecondsAfterReady)
                {
                    if (DebugViewSettings.showTpsCounter) DebugViewSettings.showTpsCounter = false;
                }
                else if (hide && !lastHideSetting)
                {
                    // Player switched the setting on later: hide the counter once.
                    DebugViewSettings.showTpsCounter = false;
                }
#endif
                lastHideSetting = hide;
            }
            catch (Exception e)
            {
                BridgeLog.Warn("slow-update", "TPS counter check failed: " + e.Message);
            }
        }

        static void Unsubscribe()
        {
            if (!subscribed) return;
            RimlingRuntime.OnSlowUpdate -= SlowUpdate;
            subscribed = false;
        }
    }
}
