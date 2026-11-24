using System;
using System.Collections.Generic;
using System.Reflection;
using Rimling.Core;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // "Reset this tab": puts the settings shown on one tab back to their defaults and keeps what the player entered
    // to connect: every key (OpenRouter, own provider, listening, speaking, Claude-compatible provider), the chosen
    // connection and program, the setup-assistant flags and the caches. Field names are listed per tab; the check
    // in SettingsResetCheck() proves that every name exists.
    public static class SettingsReset
    {
        public enum Group { Connection, Subscription, Custom, Voice, Behaviour, Creature, Advanced }

        static readonly Dictionary<Group, string[]> Fields = new Dictionary<Group, string[]>
        {
            { Group.Connection, new[] { "orTextModel", "orTextFallback", "orSttModel", "orSttFallback", "orTtsModel", "orTtsFallback", "orTtsVoice",
                "modelTier", "privacyZdr", "allowFreeModels", "capUsdPerHour", "capUsdPerDay",
                "orConnectSeconds", "orFirstProgressSeconds", "orStreamIdleSeconds", "orResponseSeconds" } },
            { Group.Subscription, new[] { "cliPathOverride", "cliModel", "cliAgyConsent", "cliClaudeModel", "cliClaudeEffort", "cliCodexModel", "cliCodexEffort",
                "cliAgyModel", "cliAgyEffort", "cliQwenModel", "cliCompatModel", "cliCompatEffort", "cliCompatPreset", "cliCompatBaseUrl", "cliCompatMetered" } },
            { Group.Custom, new[] { "customTextBaseUrl", "customTextModel", "customSttBaseUrl", "customSttModel", "customTtsBaseUrl", "customTtsModel", "customTtsVoice",
                "customContextTokens", "customMaxOutputTokens", "customReasoningParameter", "customRequestSeconds" } },
            { Group.Voice, new[] { "speechProvider", "hearingProvider", "voiceOutput", "voiceInputEnabled", "micConsentGiven", "micUnavailable", "micDevice",
                "language", "voiceVolume", "sfxVolume" } },
            { Group.Behaviour, new[] { "mode", "curiousMaxWakesPerDay", "curiousMinGapSeconds", "curiousMinSeverity", "randomMinutes", "agentEffort",
                "autopilotEffortCadence", "autopilotSeconds", "autopilotAdaptiveEffort", "autopilotFirstActionSeconds", "autopilotTurnSeconds", "autopilotPlanningScale",
                "autopilotPauseOnThreat", "researchPopupToLetter", "researchAutoPick", "researchQueueUi", "autopilotAutoSpeed", "autopilotAllowCheats",
                "autopilotWhilePaused", "autopilotSaveMinutes", "autopilotCapUsdPerHour", "confirmMode", "approvalMode", "trustMinutesDefault", "personality",
                "allowSneakyActions", "visionEnabled", "offerHelpInTrade", "offerHelpInCombat", "offerHelpInQuests", "tempAutopilotDefaultMinutes",
                "maxTier", "allowDestructive", "personaOverride", "maxRounds", "historyTurns" } },
            { Group.Creature, new[] { "skin", "creatureSize", "walkSpeed", "creatureVisible", "showInMainMenu", "fleeFromMouse", "sleepWhenBored", "reactToEvents", "homeX", "homeY" } },
            { Group.Advanced, new[] { "mcpEnabled", "mcpPort", "debugLog", "hideBridgeTpsCounter", "mcpWriteConnectionFile", "sessionLog" } }
        };

        // Names that never belong to a tab reset (keys and what the player connected); used by the check.
        public static readonly string[] Kept =
        {
            "openRouterKey", "customTextKey", "customSttKey", "customTtsKey", "cliCompatKey", "billingPath", "cliKind",
            "firstRunDone", "wizardDismissed", "settingsVersion", "devChannelEnabled", "catalogCacheJson", "catalogCachedAtUnix"
        };

        public static IEnumerable<string> FieldsOf(Group g) => Fields[g];

        // Returns the names that do not exist as public fields of RimlingSettings (empty when the table is right).
        public static List<string> SettingsResetCheck()
        {
            var missing = new List<string>();
            foreach (var kv in Fields)
                foreach (var n in kv.Value)
                    if (typeof(RimlingSettings).GetField(n, BindingFlags.Instance | BindingFlags.Public) == null) missing.Add(n);
            foreach (var n in Kept)
                if (typeof(RimlingSettings).GetField(n, BindingFlags.Instance | BindingFlags.Public) == null) missing.Add(n);
            return missing;
        }

        // Fields that belong to no tab and are not on the "kept" list (informational; the check project prints them).
        public static List<string> Unassigned()
        {
            var assigned = new HashSet<string>(Kept);
            foreach (var kv in Fields) foreach (var n in kv.Value) assigned.Add(n);
            var open = new List<string>();
            foreach (var f in typeof(RimlingSettings).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                if (!f.IsInitOnly && !f.IsLiteral && !assigned.Contains(f.Name)) open.Add(f.Name);
            return open;
        }

        public static void Reset(RimlingSettings s, Group g)
        {
            if (s == null) return;
            try
            {
                var fresh = new RimlingSettings();
                foreach (var name in Fields[g])
                {
                    var f = typeof(RimlingSettings).GetField(name, BindingFlags.Instance | BindingFlags.Public);
                    if (f == null || f.IsInitOnly || f.IsLiteral) continue;
                    f.SetValue(s, f.GetValue(fresh));
                }
                ClearFieldBuffers();
                BehaviourSection.ResetBuffers();
                SettingsApplier.MarkApi();
                SettingsApplier.MarkCli();
                SettingsApplier.MarkVoice();
                SettingsApplier.Flush(true);
                if (g == Group.Creature) { try { RimlingServices.Creature?.ReloadSkin(); } catch { } }
                if (g == Group.Advanced) { try { if (s.mcpEnabled) { RimlingServices.Mcp?.Stop(); RimlingServices.Mcp?.Start(); } else RimlingServices.Mcp?.Stop(); } catch { } }
            }
            catch (Exception e) { UiLog.Warn("reset tab " + g, e); }
        }

        // The row at the bottom of a settings tab.
        public static void DrawRow(Verse.Listing_Standard l, RimlingSettings s, Group g)
        {
            l.GapLine(14f);
            if (Widgets.ButtonText(l.GetRect(28f).LeftPart(0.45f), T("Rimling.Up.Reset.Button"), true))
                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(T("Rimling.Up.Reset.Confirm"), () => Reset(s, g), true, T("Rimling.Up.Reset.Title")));
            Note(l, T("Rimling.Up.Reset.Note"));
        }
    }
}
