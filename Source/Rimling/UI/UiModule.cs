using System;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.UI
{
    // UI module entry: registers the chat service, shows the setup assistant once at the main menu
    // on first start, opens the chat when a plan needs the player's approval, flushes settings and keeps
    // the chat key's labels translated.
    [RimlingStartup(80)]
    public static class UiModule
    {
        static ChatUiService chat;
        static float entrySince = -1f;
        static bool wizardShownThisSession;
        static string lastPlanId;

        public static void Init()
        {
            chat = new ChatUiService();
            RimlingServices.Chat = chat;
            RimlingRuntime.OnSlowUpdate += SlowUpdate;
            PlanBroker.Changed += OnPlanChanged;
            ActionAttribution.Init();
            ChatKeySetup.EnsureApplied();
        }

        public static void Shutdown()
        {
            RimlingRuntime.OnSlowUpdate -= SlowUpdate;
            PlanBroker.Changed -= OnPlanChanged;
            ActionAttribution.Shutdown();
            try { SettingsApplier.Flush(true); } catch { }
        }

        static void SlowUpdate()
        {
            try { SettingsApplier.Flush(); } catch (Exception e) { UiLog.Warn("flush", e); }
            try { Window_RimlingChat.CleanupOrphans(); } catch (Exception e) { UiLog.Warn("chat orphans", e); }
            ChatKeySetup.EnsureApplied();   // after a language switch the key labels come back in English
            try { MaybeShowFirstRunWizard(); } catch (Exception e) { UiLog.Warn("first run", e); }
        }

        // ~3 s after reaching the main menu, once, while no other dialog or new-game page is open.
        static void MaybeShowFirstRunWizard()
        {
            var s = RimlingMod.Settings;
            if (s == null || s.firstRunDone || s.wizardDismissed || wizardShownThisSession) { entrySince = -1f; return; }
            if (Current.ProgramState != ProgramState.Entry || LongEventHandler.AnyEventNowOrWaiting) { entrySince = -1f; return; }
            WindowStack st;
            try { st = Find.WindowStack; } catch { st = null; }
            if (st == null) return;
            float now = Time.realtimeSinceStartup;
            if (entrySince < 0f) { entrySince = now; return; }
            if (now - entrySince < 3f) return;
            if (st.AnyWindowAbsorbingAllInput) return;
            var windows = st.Windows;
            for (int i = 0; i < windows.Count; i++) if (windows[i] is RimWorld.Page) return;
            wizardShownThisSession = true;
            st.Add(new Dialog_RimlingSetup());
        }

        static void OnPlanChanged()
        {
            try
            {
                var p = PlanBroker.Current;
                if (!PlanCardDrawer.IsPending(p) || p.Id == lastPlanId) return;
                lastPlanId = p.Id;
                Window_RimlingChat.ShowChatTab();
                chat?.Open();
                RimlingServices.Creature?.Emote("question", 3f);
            }
            catch (Exception e) { UiLog.Warn("plan changed", e); }
        }
    }
}
