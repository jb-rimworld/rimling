using System;
using System.Collections.Generic;
using Rimling.Core;
using RimWorld;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // Mod settings page (RimlingMod.DoSettingsWindowContents → RimlingBootstrap → here).
    // Tabs: Connection | Subscription (CLI) | Custom | Voice | Behaviour | Creature | Advanced.
    public static class SettingsUI
    {
        enum Tab { Connection, Subscription, Custom, Voice, Behaviour, Creature, Advanced }

        static Tab tab = Tab.Connection;
        static List<TabRecord> tabs;
        static LoadedLanguage tabsLang;
        static readonly Dictionary<Tab, ScrollListing> scrolls = new Dictionary<Tab, ScrollListing>();
        static Window hostFixed;
        static readonly BillingPath[] Paths = { BillingPath.OpenRouter, BillingPath.Cli, BillingPath.Custom, BillingPath.None };

        static void BuildTabs()
        {
            if (tabs != null && ReferenceEquals(tabsLang, LanguageDatabase.activeLanguage)) return;
            tabsLang = LanguageDatabase.activeLanguage;
            tabs = new List<TabRecord>();
            foreach (Tab t in Enum.GetValues(typeof(Tab)))
            {
                var tt = t;
                tabs.Add(new TabRecord(T("Rimling.UI.Settings.Tab" + t), () => tab = tt, () => tab == tt));
            }
        }

        static ScrollListing ScrollFor(Tab t)
        {
            if (!scrolls.TryGetValue(t, out var sc)) { sc = new ScrollListing(); scrolls[t] = sc; }
            return sc;
        }

        // Enter inside a text field must not close the settings window.
        static void FixHostDialog()
        {
            try
            {
                var host = Find.WindowStack.WindowOfType<Dialog_ModSettings>();
                if (host == null || ReferenceEquals(host, hostFixed)) return;
                host.closeOnAccept = false;
                hostFixed = host;
                BehaviourSection.ResetBuffers();
            }
            catch { }
        }

        public static void Draw(Rect inRect, RimlingSettings s)
        {
            if (s == null) return;
            FixHostDialog();
            BuildTabs();
            try
            {
                // top row: status + setup assistant
                var top = new Rect(inRect.x, inRect.y, inRect.width, 32f);
                if (Widgets.ButtonText(new Rect(top.xMax - 220f, top.y, 220f, 30f), T("Rimling.UI.Settings.RunWizard")))
                    Find.WindowStack.Add(new Dialog_RimlingSetup());
                Text.Anchor = TextAnchor.MiddleLeft;
                CliHealth.Touch(s);   // looks at the subscription program while this window is open (throttled)
                string statusText = ConnectionStatus.Line(s, StatusLine(s));
                if (StartupReport.CoreFailed) statusText += "  " + T("Rimling.Up.Status.CoreFailed");
                LabelColored(new Rect(top.x, top.y, top.width - 230f, 30f), statusText, StartupReport.CoreFailed ? Bad : ConnectionStatus.ColorFor(s));
                Text.Anchor = TextAnchor.UpperLeft;

                // second row, same on every tab: "Thinking: … · Listening: … · Speaking: …"
                float sumH = Mathf.Min(EngineSummary.Height(s, inRect.width), 40f);
                EngineSummary.Draw(new Rect(inRect.x, top.y + 32f, inRect.width, sumH), s);
                float headH = 32f + sumH + 8f;

                int rows = inRect.width < 760f ? 2 : 1;
                float tabsH = TabDrawer.TabHeight + (rows - 1) * 31f;
                var body = new Rect(inRect.x, inRect.y + headH + tabsH, inRect.width, inRect.height - headH - tabsH);
                Widgets.DrawMenuSection(body);
#if RW15_OR_NEWER
                if (rows > 1) TabDrawer.DrawTabs(body, tabs, rows, null);
#else
                if (rows > 1) TabDrawer.DrawTabs(body, tabs, rows);
#endif
                else TabDrawer.DrawTabs(body, tabs);

                var sc = ScrollFor(tab);
                var l = sc.Begin(body.ContractedBy(12f));
                try { DrawTab(l, s); }
                catch (Exception e) { UiLog.Warn("settings tab " + tab, e); }
                finally { sc.End(); }
            }
            catch (Exception e) { UiLog.Warn("settings", e); }
            finally
            {
                Text.Font = GameFont.Small;
                Text.Anchor = TextAnchor.UpperLeft;
                GUI.color = Color.white;
            }
        }

        static string StatusLine(RimlingSettings s)
        {
            switch (s.billingPath)
            {
                case BillingPath.OpenRouter:
                    return string.IsNullOrEmpty(s.openRouterKey) ? T("Rimling.UI.Settings.StatusOrNoKey") : T("Rimling.UI.Settings.StatusOr");
                case BillingPath.Cli:
                    // Qwen Code and other providers behind Claude Code are accounts, not subscriptions.
                    if (s.cliKind == CliKind.QwenCode || s.cliKind == CliKind.ClaudeCompatible)
                        return T("Rimling.UI.S2.StatusCliAccount", SubscriptionName(s.cliKind));
                    return T("Rimling.UI.Settings.StatusCli", SubscriptionName(s.cliKind));
                case BillingPath.Custom:
                    return s.HasChatBackendConfigured() ? T("Rimling.UI.Settings.StatusCustom") : T("Rimling.UI.Custom.TextMissing");
                default: return T("Rimling.UI.Settings.StatusNone");
            }
        }

        static void DrawTab(Listing_Standard l, RimlingSettings s)
        {
            switch (tab)
            {
                case Tab.Connection:
                    DrawPathChooser(l, s);
                    l.GapLine(14f);
                    Header(l, T("Rimling.UI.Settings.OrTitle"));
                    Note(l, MicSupported ? T("Rimling.UI.Settings.OrIntro") : T("Rimling.UI.S2.OrIntroNoMic"));
                    if (OpenRouterSection.ThinkingLocked(s)) Note(l, OpenRouterSection.ThinkingLockedText(s), Warn);
                    OpenRouterSection.DrawKey(l, s);
                    l.GapLine(14f);
                    OpenRouterSection.DrawQuality(l, s);
                    l.Gap(8f);
                    OpenRouterSection.DrawModels(l, s);
                    l.Gap(8f);
                    OpenRouterSection.DrawCurrentModels(l, s);
                    l.GapLine(14f);
                    OpenRouterSection.DrawMoney(l, s);
                    break;
                case Tab.Subscription:
                    Header(l, T("Rimling.UI.Settings.CliTitle"));
                    if (s.billingPath != BillingPath.Cli) Note(l, T("Rimling.UI.Settings.CliNotActive"), Warn);
                    CliSection.Draw(l, s, false);
                    break;
                case Tab.Custom:
                    Header(l, T("Rimling.UI.Settings.CustomTitle"));
                    if (s.billingPath != BillingPath.Custom)
                    {
                        Note(l, T("Rimling.UI.Settings.CustomNotActive"), Warn);
                        if (Widgets.ButtonText(l.GetRect(28f).LeftPart(0.45f), T("Rimling.UI.Settings.UseCustom")))
                        { s.billingPath = BillingPath.Custom; SettingsApplier.MarkApi(); }
                    }
                    CustomSection.Draw(l, s, false);
                    break;
                case Tab.Voice:
                    Header(l, MicSupported ? T("Rimling.UI.Settings.VoiceTitle") : T("Rimling.UI.S2.Voice.TitleNoMic"));
                    VoiceSection.Draw(l, s, false);
                    break;
                case Tab.Behaviour:
                    Header(l, T("Rimling.UI.Settings.BehaviourTitle"));
                    BehaviourSection.DrawMode(l, s);
                    l.GapLine(14f);
                    BehaviourSection.DrawApproval(l, s, false);
                    l.GapLine(14f);
                    BehaviourSection.DrawPermissions(l, s);
                    l.GapLine(14f);
                    BehaviourSection.DrawPersonality(l, s);
                    l.GapLine(14f);
                    BehaviourSection.DrawOffers(l, s, false);
                    l.GapLine(14f);
                    BehaviourSection.DrawAdvanced(l, s);
                    break;
                case Tab.Creature:
                    Header(l, T("Rimling.UI.Settings.CreatureTitle"));
                    CreatureSection.DrawSkins(l, s);
                    CreatureSection.DrawManners(l, s);
                    DrawHotkeyNote(l);
                    break;
                case Tab.Advanced:
                    Header(l, T("Rimling.UI.Settings.AdvancedTitle"));
                    AdvancedSection.Draw(l, s);
                    break;
            }
            SettingsReset.DrawRow(l, s, ResetGroup(tab));
        }

        static SettingsReset.Group ResetGroup(Tab t)
        {
            switch (t)
            {
                case Tab.Subscription: return SettingsReset.Group.Subscription;
                case Tab.Custom: return SettingsReset.Group.Custom;
                case Tab.Voice: return SettingsReset.Group.Voice;
                case Tab.Behaviour: return SettingsReset.Group.Behaviour;
                case Tab.Creature: return SettingsReset.Group.Creature;
                case Tab.Advanced: return SettingsReset.Group.Advanced;
                default: return SettingsReset.Group.Connection;
            }
        }

        static void DrawPathChooser(Listing_Standard l, RimlingSettings s)
        {
            Header(l, T("Rimling.UI.Settings.PathTitle"));
            foreach (var p in Paths)
            {
                if (l.RadioButton(T("Rimling.UI.Setup.Path" + p), s.billingPath == p, 8f) && s.billingPath != p)
                {
                    s.billingPath = p;
                    SettingsApplier.MarkApi();
                    SettingsApplier.MarkCli();
                    if (p == BillingPath.Cli) CliSection.DetectAll();
                }
            }
            l.Gap(4f);
            LocalAiCard.Draw(l, s);
            if (s.billingPath == BillingPath.Cli) Note(l, T("Rimling.UI.Settings.SeeCliTab"), Accent);
            if (s.billingPath == BillingPath.Custom) Note(l, T("Rimling.UI.Settings.SeeCustomTab"), Accent);
        }

        static void DrawHotkeyNote(Listing_Standard l)
        {
            string key = ChatHotkeyPatch.KeyLabel();
            SubHeader(l, T("Rimling.UI.Settings.HotkeyTitle"));
            Note(l, string.IsNullOrEmpty(key) ? T("Rimling.UI.Settings.HotkeyNone") : T("Rimling.UI.Settings.Hotkey", key));
        }
    }
}
