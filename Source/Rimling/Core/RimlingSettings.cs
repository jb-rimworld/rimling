using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace Rimling.Core
{
    public enum BillingPath { None, OpenRouter, Cli, Custom }
    // Saved by name. New kinds are APPENDED so older numeric uses stay valid.
    // QwenCode: Alibaba's Qwen Code CLI. ClaudeCompatible: the Claude Code CLI pointed at an Anthropic-compatible
    // endpoint of another provider (cliCompatBaseUrl / cliCompatKey / cliCompatModel, presets in CliCompatPresets).
    public enum CliKind { ClaudeCode, Codex, Antigravity, QwenCode, ClaudeCompatible }
    public enum ModelTier { Thrifty, Balanced, Best }
    // Auto (VoiceEngines.ResolveTts/ResolveStt): own server when text also runs there (billing Custom) and an
    // address is set, else OpenRouter whenever a key is set (any billing path), else own server if set, else the
    // computer voice (speech only; hearing then has nothing).
    public enum SpeechProvider { Auto, OpenRouter, Custom, System, Off }   // TTS source
    public enum HearingProvider { Auto, OpenRouter, Custom, Off }          // STT source
    public enum VoiceOutput { Off, Babble, Speech }
    public enum CompanionMode { OnDemand, Curious, Random, Autopilot }
    public enum ConfirmMode { AskFirst, JustDoIt }                        // LEGACY (round 1); approvalMode decides now
    // Who approves the model's changes (separate from the behaviour mode):
    //   AlwaysAsk   – every change of the model waits for the player's OK (plan card / creature bubble)
    //   Auto        – the model itself judges: only calls it marks with the reserved argument "confirm": true wait
    //   AlwaysAllow – changes run without asking
    public enum ApprovalMode { AlwaysAsk, Auto, AlwaysAllow }

    public class RimlingSettings : ModSettings
    {
        // Bumped when a load needs a migration (see Migrate). Always saved.
        public const int CurrentSettingsVersion = 2;
        public int settingsVersion = CurrentSettingsVersion;

        // Personality presets (ids; labels are translated by the UI as "Rimling.UI.Personality.<id>").
        public static readonly string[] PersonalityIds = { "friendly", "good", "evil", "sneaky", "chaotic", "caring", "sarcastic", "royal" };
        public const string DefaultPersonality = "friendly";

        // ---- setup ----
        public bool firstRunDone = false;
        public bool wizardDismissed = false;          // "Do not ask again": the setup assistant no longer opens by itself at game start
        public BillingPath billingPath = BillingPath.None;

        // ---- OpenRouter (one key for everything) ----
        public string openRouterKey = "";
        public string orTextModel = "", orTextFallback = "";
        public string orSttModel = "", orSttFallback = "";
        public string orTtsModel = "", orTtsFallback = "";
        public string orTtsVoice = "";
        public ModelTier modelTier = ModelTier.Balanced;
        public bool privacyZdr = false;              // only providers with zero data retention
        public bool allowFreeModels = false;

        // ---- spending caps (USD; OpenRouter/custom) ----
        public float capUsdPerHour = 0.50f;
        public float capUsdPerDay = 2.00f;

        // ---- CLI (use an existing AI subscription) ----
        public CliKind cliKind = CliKind.ClaudeCode;
        public string cliPathOverride = "";
        public string cliModel = "";                  // LEGACY (round 1, one model for whichever CLI): migrated once into the per-CLI field; use CliModelFor
        public bool cliAgyConsent = false;            // Antigravity needs a private HOME that links the user's Google login (experimental)
        // Per-CLI model / effort ("" = the CLI's default). Read/write through CliModelFor/CliEffortFor/SetCliModel/SetCliEffort.
        public string cliClaudeModel = "", cliClaudeEffort = "";
        public string cliCodexModel = "", cliCodexEffort = "";
        public string cliAgyModel = "", cliAgyEffort = "";
        public string cliQwenModel = "";
        public string cliCompatModel = "", cliCompatEffort = "";
        // Claude Code CLI against an Anthropic-compatible endpoint (CliKind.ClaudeCompatible). The key is a secret:
        // never log it, never put it on a command line (environment only).
        public string cliCompatPreset = "minimax";    // CliCompatPresets id: minimax | zai | moonshot | deepseek | custom
        public string cliCompatBaseUrl = "";          // only used with preset "custom" (CliCompatPresets.EffectiveBaseUrl)
        public string cliCompatKey = "";
        public bool cliCompatMetered = true;          // the compatible provider bills per use (API key), not a flat coding plan

        // ---- custom providers (OpenAI-compatible) ----
        public string customTextBaseUrl = "", customTextKey = "", customTextModel = "";
        public string customSttBaseUrl = "", customSttKey = "", customSttModel = "";
        public string customTtsBaseUrl = "", customTtsKey = "", customTtsModel = "", customTtsVoice = "";

        // ---- voice ----
        public SpeechProvider speechProvider = SpeechProvider.Auto;
        public HearingProvider hearingProvider = HearingProvider.Auto;
        public VoiceOutput voiceOutput = VoiceOutput.Babble;
        public bool voiceInputEnabled = false;
        public bool micConsentGiven = false;          // user acknowledged the first-use warning
        public bool micUnavailable = false;           // probe failed → text input only
        public string micDevice = "";
        public string language = "";                  // "" = follow game language
        public float voiceVolume = 0.85f;
        public float sfxVolume = 0.6f;

        // ---- behaviour ----
        public CompanionMode mode = CompanionMode.OnDemand;
        public int curiousMaxWakesPerDay = 6;         // per in-game day
        public float curiousMinGapSeconds = 120f;     // real seconds
        public int curiousMinSeverity = 2;
        public float randomMinutes = 12f;
        public string agentEffort = "medium";
        public bool autopilotEffortCadence = true;
        public float autopilotSeconds = 90f; // optional manual cadence when profile cadence is off
        public int customContextTokens = 65536, customMaxOutputTokens = 16384;
        public string customReasoningParameter = "";
        public bool autopilotAdaptiveEffort = true;
        public int autopilotFirstActionSeconds = 120;
        public int autopilotTurnSeconds = 300;
        public float autopilotPlanningScale = 1f;
        public int orConnectSeconds = 30, orFirstProgressSeconds = 90, orStreamIdleSeconds = 45, orResponseSeconds = 300;
        public int customRequestSeconds = 180;
        public bool autopilotPauseOnThreat = false;     // false: the autopilot defends the colony itself (draft, fight, rescue)
        public bool researchPopupToLetter = true;   // research-finished window -> letter (no pause)
        public bool researchAutoPick = true;        // nothing researched and nothing queued -> cheapest project
        public bool researchQueueUi = true;         // Shift+click queue in the Research tab
        public bool autopilotAutoSpeed = true;          // autopilot keeps fast speed when calm and normal in fights
        public bool autopilotAllowCheats = false;       // false: the autopilot plays fair (normal player actions only, whatever the permission tier)
        public bool autopilotWhilePaused = true;        // autopilot cycles also run while the game is paused (it may resume it)
        public float autopilotSaveMinutes = 20f;        // the autopilot saves to its own two slots every N real minutes (0 = off)
        public float autopilotCapUsdPerHour = 1.00f;
        public ConfirmMode confirmMode = ConfirmMode.AskFirst;   // LEGACY: PlanBroker uses approvalMode
        public ApprovalMode approvalMode = ApprovalMode.Auto;
        public int trustMinutesDefault = 5;           // "approve everything for X minutes" on a plan card (1..120)
        public string personality = DefaultPersonality;   // PersonalityIds
        public bool allowSneakyActions = false;       // "sneaky" personality may do secret (revealed later) actions
        public bool visionEnabled = true;             // the model may take in-game screenshots (tool) and look at them
        // Contextual help offers (a bubble with two buttons at the creature) and the temporary autopilot.
        public bool offerHelpInTrade = true;
        public bool offerHelpInCombat = true;
        public bool offerHelpInQuests = true;
        public float tempAutopilotDefaultMinutes = 10f;   // real minutes for "take over for a while"
        public ToolTier maxTier = ToolTier.Help;
        public bool allowDestructive = false;
        public string personaOverride = "";
        public int maxRounds = 14;
        public int historyTurns = 16;

        // ---- creature ----
        public string skin = "Rimling_Pip";
        public float creatureSize = 110f;             // UI px at UI scale 1 (zoom independent)
        public float walkSpeed = 1f;
        public bool creatureVisible = true;
        public bool showInMainMenu = true;
        public bool fleeFromMouse = true;
        public bool sleepWhenBored = true;
        public bool reactToEvents = true;
        public float homeX = -1f, homeY = -1f;        // normalized preferred spot (-1 = none)

        // ---- advanced ----
        public bool mcpEnabled = true;
        public int mcpPort = 0;                       // 0 = auto (47850..47870)
        public bool debugLog = false;
        public bool hideBridgeTpsCounter = true;      // RimBridgeServer turns on a TPS counter; hide it for players
        public bool mcpWriteConnectionFile = false;   // writes <SaveData>/Rimling/mcp-connection.json (url+token, 0600) for external agents
        // Hidden developer switch (never shown in the UI; set it by hand in the settings file). Only together with
        // debugLog it opens the local test channel (DevChannel: dev-inbox.txt / dev-outbox.txt), which can approve
        // plans and change permissions. The normal "debug log" toggle alone never opens it.
        public bool devChannelEnabled = false;
        public bool sessionLog = false;               // detailed JSONL protocol (off by default: up to 2.5 GiB of files; switch on for bug reports/tests) of turns and tool calls (<SaveData>/Rimling/logs)

        // ---- caches (not user facing) ----
        public string catalogCacheJson = "";
        public long catalogCachedAtUnix = 0;

        public bool HasChatBackendConfigured()
        {
            switch (billingPath)
            {
                case BillingPath.OpenRouter: return !string.IsNullOrEmpty(openRouterKey);
                case BillingPath.Cli:
                    // Not "true" any more: a program that was not found, a missing login, or a missing key/OK is known
                    // not to work. Unknown (not looked at yet) still counts as usable.
                    var cs = CliHealth.StateFor(this);
                    return cs == CliState.Unknown || cs == CliState.Ready;
                case BillingPath.Custom: return !string.IsNullOrEmpty(customTextBaseUrl) && !string.IsNullOrEmpty(customTextModel);
                default: return false;
            }
        }

        // ---- helpers (any thread; plain field reads) ----

        public bool UsesOpenRouterForText => billingPath == BillingPath.OpenRouter;
        public bool UsesCliForText => billingPath == BillingPath.Cli;
        public bool UsesCustomForText => billingPath == BillingPath.Custom;
        public bool HasOpenRouterKey => !string.IsNullOrWhiteSpace(openRouterKey);

        public int TrustMinutesClamped => Mathf.Clamp(trustMinutesDefault, 1, 120);
        public float TempAutopilotMinutesClamped => Mathf.Clamp(tempAutopilotDefaultMinutes, 1f, 240f);

        // A known personality id ("friendly" when unknown/empty).
        public string EffectivePersonality()
        {
            string p = (personality ?? "").Trim().ToLowerInvariant();
            foreach (var id in PersonalityIds) if (id == p) return id;
            return DefaultPersonality;
        }

        // The model chosen for a CLI ("" = the CLI's default).
        public string CliModelFor(CliKind k)
        {
            switch (k)
            {
                case CliKind.ClaudeCode: return cliClaudeModel ?? "";
                case CliKind.Codex: return cliCodexModel ?? "";
                case CliKind.Antigravity: return cliAgyModel ?? "";
                case CliKind.QwenCode: return cliQwenModel ?? "";
                case CliKind.ClaudeCompatible: return cliCompatModel ?? "";
                default: return "";
            }
        }

        // The effort level chosen for a CLI ("" = default; Qwen Code has none).
        public string CliEffortFor(CliKind k)
        {
            switch (k)
            {
                case CliKind.ClaudeCode: return cliClaudeEffort ?? "";
                case CliKind.Codex: return cliCodexEffort ?? "";
                case CliKind.Antigravity: return cliAgyEffort ?? "";
                case CliKind.ClaudeCompatible: return cliCompatEffort ?? "";
                default: return "";
            }
        }

        public void SetCliModel(CliKind k, string model)
        {
            model = (model ?? "").Trim();
            switch (k)
            {
                case CliKind.ClaudeCode: cliClaudeModel = model; break;
                case CliKind.Codex: cliCodexModel = model; break;
                case CliKind.Antigravity: cliAgyModel = model; break;
                case CliKind.QwenCode: cliQwenModel = model; break;
                case CliKind.ClaudeCompatible: cliCompatModel = model; break;
            }
        }

        public void SetCliEffort(CliKind k, string effort)
        {
            effort = (effort ?? "").Trim();
            switch (k)
            {
                case CliKind.ClaudeCode: cliClaudeEffort = effort; break;
                case CliKind.Codex: cliCodexEffort = effort; break;
                case CliKind.Antigravity: cliAgyEffort = effort; break;
                case CliKind.ClaudeCompatible: cliCompatEffort = effort; break;
            }
        }

        public string EffectiveLanguageName()
        {
            if (!string.IsNullOrEmpty(language)) return language;
            try { return LanguageDatabase.activeLanguage?.FriendlyNameEnglish ?? "English"; } catch { return "English"; }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            if (Scribe.mode == LoadSaveMode.Saving) CleanTextsForXml();
            Scribe_Values.Look(ref settingsVersion, "settingsVersion", 0, forceSave: true);   // missing = a file from before round 2
            Scribe_Values.Look(ref firstRunDone, "firstRunDone", false);
            Scribe_Values.Look(ref wizardDismissed, "wizardDismissed", false);
            Scribe_Values.Look(ref billingPath, "billingPath", BillingPath.None);
            Scribe_Values.Look(ref openRouterKey, "openRouterKey", "");
            Scribe_Values.Look(ref orTextModel, "orTextModel", "");
            Scribe_Values.Look(ref orTextFallback, "orTextFallback", "");
            Scribe_Values.Look(ref orSttModel, "orSttModel", "");
            Scribe_Values.Look(ref orSttFallback, "orSttFallback", "");
            Scribe_Values.Look(ref orTtsModel, "orTtsModel", "");
            Scribe_Values.Look(ref orTtsFallback, "orTtsFallback", "");
            Scribe_Values.Look(ref orTtsVoice, "orTtsVoice", "");
            Scribe_Values.Look(ref modelTier, "modelTier", ModelTier.Balanced);
            Scribe_Values.Look(ref privacyZdr, "privacyZdr", false);
            Scribe_Values.Look(ref allowFreeModels, "allowFreeModels", false);
            Scribe_Values.Look(ref capUsdPerHour, "capUsdPerHour", 0.5f);
            Scribe_Values.Look(ref capUsdPerDay, "capUsdPerDay", 2f);
            Scribe_Values.Look(ref cliKind, "cliKind", CliKind.ClaudeCode);
            Scribe_Values.Look(ref cliPathOverride, "cliPathOverride", "");
            Scribe_Values.Look(ref cliModel, "cliModel", "");
            Scribe_Values.Look(ref cliAgyConsent, "cliAgyConsent", false);
            Scribe_Values.Look(ref cliClaudeModel, "cliClaudeModel", "");
            Scribe_Values.Look(ref cliClaudeEffort, "cliClaudeEffort", "");
            Scribe_Values.Look(ref cliCodexModel, "cliCodexModel", "");
            Scribe_Values.Look(ref cliCodexEffort, "cliCodexEffort", "");
            Scribe_Values.Look(ref cliAgyModel, "cliAgyModel", "");
            Scribe_Values.Look(ref cliAgyEffort, "cliAgyEffort", "");
            Scribe_Values.Look(ref cliQwenModel, "cliQwenModel", "");
            Scribe_Values.Look(ref cliCompatModel, "cliCompatModel", "");
            Scribe_Values.Look(ref cliCompatMetered, "cliCompatMetered", true);
            Scribe_Values.Look(ref cliCompatEffort, "cliCompatEffort", "");
            Scribe_Values.Look(ref cliCompatPreset, "cliCompatPreset", "minimax");
            Scribe_Values.Look(ref cliCompatBaseUrl, "cliCompatBaseUrl", "");
            Scribe_Values.Look(ref cliCompatKey, "cliCompatKey", "");
            Scribe_Values.Look(ref customTextBaseUrl, "customTextBaseUrl", "");
            Scribe_Values.Look(ref customTextKey, "customTextKey", "");
            Scribe_Values.Look(ref customTextModel, "customTextModel", "");
            Scribe_Values.Look(ref customSttBaseUrl, "customSttBaseUrl", "");
            Scribe_Values.Look(ref customSttKey, "customSttKey", "");
            Scribe_Values.Look(ref customSttModel, "customSttModel", "");
            Scribe_Values.Look(ref customTtsBaseUrl, "customTtsBaseUrl", "");
            Scribe_Values.Look(ref customTtsKey, "customTtsKey", "");
            Scribe_Values.Look(ref customTtsModel, "customTtsModel", "");
            Scribe_Values.Look(ref customTtsVoice, "customTtsVoice", "");
            Scribe_Values.Look(ref speechProvider, "speechProvider", SpeechProvider.Auto);
            Scribe_Values.Look(ref hearingProvider, "hearingProvider", HearingProvider.Auto);
            Scribe_Values.Look(ref voiceOutput, "voiceOutput", VoiceOutput.Babble);
            Scribe_Values.Look(ref voiceInputEnabled, "voiceInputEnabled", false);
            Scribe_Values.Look(ref micConsentGiven, "micConsentGiven", false);
            Scribe_Values.Look(ref micUnavailable, "micUnavailable", false);
            Scribe_Values.Look(ref micDevice, "micDevice", "");
            Scribe_Values.Look(ref language, "language", "");
            Scribe_Values.Look(ref voiceVolume, "voiceVolume", 0.85f);
            Scribe_Values.Look(ref sfxVolume, "sfxVolume", 0.6f);
            Scribe_Values.Look(ref mode, "mode", CompanionMode.OnDemand);
            Scribe_Values.Look(ref curiousMaxWakesPerDay, "curiousMaxWakesPerDay", 6);
            Scribe_Values.Look(ref curiousMinGapSeconds, "curiousMinGapSeconds", 120f);
            Scribe_Values.Look(ref curiousMinSeverity, "curiousMinSeverity", 2);
            Scribe_Values.Look(ref randomMinutes, "randomMinutes", 12f);
            Scribe_Values.Look(ref autopilotSeconds, "autopilotSeconds", 90f);
            Scribe_Values.Look(ref agentEffort, "agentEffort", "medium");
            // A file without this key predates the effort cadence: keep the player's own autopilotSeconds. Fresh installs
            // start from the field default (true); forceSave keeps "true" in the file from now on.
            Scribe_Values.Look(ref autopilotEffortCadence, "autopilotEffortCadence", false, forceSave: true);
            Scribe_Values.Look(ref customContextTokens, "customContextTokens", 65536);
            Scribe_Values.Look(ref customMaxOutputTokens, "customMaxOutputTokens", 16384);
            Scribe_Values.Look(ref customReasoningParameter, "customReasoningParameter", "");
            Scribe_Values.Look(ref autopilotAdaptiveEffort, "autopilotAdaptiveEffort", true);
            Scribe_Values.Look(ref autopilotFirstActionSeconds, "autopilotFirstActionSeconds", 120);
            Scribe_Values.Look(ref autopilotTurnSeconds, "autopilotTurnSeconds", 300);
            Scribe_Values.Look(ref autopilotPlanningScale, "autopilotPlanningScale", 1f);
            Scribe_Values.Look(ref orConnectSeconds, "orConnectSeconds", 30);
            Scribe_Values.Look(ref orFirstProgressSeconds, "orFirstProgressSeconds", 90);
            Scribe_Values.Look(ref orStreamIdleSeconds, "orStreamIdleSeconds", 45);
            Scribe_Values.Look(ref orResponseSeconds, "orResponseSeconds", 300);
            Scribe_Values.Look(ref customRequestSeconds, "customRequestSeconds", 180);

            Scribe_Values.Look(ref autopilotPauseOnThreat, "autopilotPauseOnThreat2", false);   // new key: old saved "true" defaults must not keep pausing
            Scribe_Values.Look(ref autopilotWhilePaused, "autopilotWhilePaused", true);
            Scribe_Values.Look(ref autopilotAllowCheats, "autopilotAllowCheats", false);
            Scribe_Values.Look(ref autopilotAutoSpeed, "autopilotAutoSpeed", true);
            Scribe_Values.Look(ref researchPopupToLetter, "researchPopupToLetter", true);
            Scribe_Values.Look(ref researchAutoPick, "researchAutoPick", true);
            Scribe_Values.Look(ref researchQueueUi, "researchQueueUi", true);
            Scribe_Values.Look(ref autopilotSaveMinutes, "autopilotSaveMinutes", 20f);
            Scribe_Values.Look(ref autopilotCapUsdPerHour, "autopilotCapUsdPerHour", 1f);
            Scribe_Values.Look(ref confirmMode, "confirmMode", ConfirmMode.AskFirst);
            Scribe_Values.Look(ref approvalMode, "approvalMode", ApprovalMode.Auto);
            Scribe_Values.Look(ref trustMinutesDefault, "trustMinutesDefault", 5);
            Scribe_Values.Look(ref personality, "personality", DefaultPersonality);
            Scribe_Values.Look(ref allowSneakyActions, "allowSneakyActions", false);
            Scribe_Values.Look(ref visionEnabled, "visionEnabled", true);
            Scribe_Values.Look(ref offerHelpInTrade, "offerHelpInTrade", true);
            Scribe_Values.Look(ref offerHelpInCombat, "offerHelpInCombat", true);
            Scribe_Values.Look(ref offerHelpInQuests, "offerHelpInQuests", true);
            Scribe_Values.Look(ref tempAutopilotDefaultMinutes, "tempAutopilotDefaultMinutes", 10f);
            Scribe_Values.Look(ref maxTier, "maxTier", ToolTier.Help);
            Scribe_Values.Look(ref allowDestructive, "allowDestructive", false);
            Scribe_Values.Look(ref personaOverride, "personaOverride", "");
            Scribe_Values.Look(ref maxRounds, "maxRounds", 14);
            Scribe_Values.Look(ref historyTurns, "historyTurns", 16);
            Scribe_Values.Look(ref skin, "skin", "Rimling_Pip");
            Scribe_Values.Look(ref creatureSize, "creatureSize", 110f);
            Scribe_Values.Look(ref walkSpeed, "walkSpeed", 1f);
            Scribe_Values.Look(ref creatureVisible, "creatureVisible", true);
            Scribe_Values.Look(ref showInMainMenu, "showInMainMenu", true);
            Scribe_Values.Look(ref fleeFromMouse, "fleeFromMouse", true);
            Scribe_Values.Look(ref sleepWhenBored, "sleepWhenBored", true);
            Scribe_Values.Look(ref reactToEvents, "reactToEvents", true);
            Scribe_Values.Look(ref homeX, "homeX", -1f);
            Scribe_Values.Look(ref homeY, "homeY", -1f);
            Scribe_Values.Look(ref mcpEnabled, "mcpEnabled", true);
            Scribe_Values.Look(ref mcpPort, "mcpPort", 0);
            Scribe_Values.Look(ref debugLog, "debugLog", false);
            Scribe_Values.Look(ref hideBridgeTpsCounter, "hideBridgeTpsCounter", true);
            Scribe_Values.Look(ref mcpWriteConnectionFile, "mcpWriteConnectionFile", false);
            Scribe_Values.Look(ref devChannelEnabled, "devChannelEnabled", false);
            Scribe_Values.Look(ref sessionLog, "sessionLog", false);
            Scribe_Values.Look(ref catalogCacheJson, "catalogCacheJson", "");
            Scribe_Values.Look(ref catalogCachedAtUnix, "catalogCachedAtUnix", 0L);
            if (Scribe.mode == LoadSaveMode.LoadingVars) AfterLoad();
        }

        // Settings are loaded once per start (LoadingVars). Brings older files up to date and keeps values sane.
        void AfterLoad()
        {
            if (settingsVersion < 2)
            {
                // Round 1 had one approval switch: "just do it" becomes "always allow"; "ask first" (the old default,
                // never written to the file) becomes the new default "automatic".
                if (confirmMode == ConfirmMode.JustDoIt) approvalMode = ApprovalMode.AlwaysAllow;
                // Round 1 had one model field for whichever CLI was selected.
                if (!string.IsNullOrWhiteSpace(cliModel) && string.IsNullOrWhiteSpace(CliModelFor(cliKind))) SetCliModel(cliKind, cliModel);
                settingsVersion = CurrentSettingsVersion;
            }
            if (!System.Enum.IsDefined(typeof(ApprovalMode), approvalMode)) approvalMode = ApprovalMode.Auto;
            if (!System.Enum.IsDefined(typeof(CliKind), cliKind)) cliKind = CliKind.ClaudeCode;
            trustMinutesDefault = Mathf.Clamp(trustMinutesDefault, 1, 120);
            tempAutopilotDefaultMinutes = Mathf.Clamp(tempAutopilotDefaultMinutes, 1f, 240f);
            personality = EffectivePersonality();
            if (string.IsNullOrWhiteSpace(cliCompatPreset)) cliCompatPreset = "minimax";
        }

        // Pasted or downloaded text can contain characters the settings XML cannot hold (the whole file would fail
        // to save and every key and option would be lost on the next start).
        void CleanTextsForXml()
        {
            openRouterKey = XmlSafe.Clean(openRouterKey);
            orTextModel = XmlSafe.Clean(orTextModel); orTextFallback = XmlSafe.Clean(orTextFallback);
            orSttModel = XmlSafe.Clean(orSttModel); orSttFallback = XmlSafe.Clean(orSttFallback);
            orTtsModel = XmlSafe.Clean(orTtsModel); orTtsFallback = XmlSafe.Clean(orTtsFallback);
            orTtsVoice = XmlSafe.Clean(orTtsVoice);
            cliPathOverride = XmlSafe.Clean(cliPathOverride); cliModel = XmlSafe.Clean(cliModel);
            cliClaudeModel = XmlSafe.Clean(cliClaudeModel); cliClaudeEffort = XmlSafe.Clean(cliClaudeEffort);
            cliCodexModel = XmlSafe.Clean(cliCodexModel); cliCodexEffort = XmlSafe.Clean(cliCodexEffort);
            cliAgyModel = XmlSafe.Clean(cliAgyModel); cliAgyEffort = XmlSafe.Clean(cliAgyEffort);
            cliQwenModel = XmlSafe.Clean(cliQwenModel);
            cliCompatModel = XmlSafe.Clean(cliCompatModel); cliCompatEffort = XmlSafe.Clean(cliCompatEffort);
            cliCompatPreset = XmlSafe.Clean(cliCompatPreset); cliCompatBaseUrl = XmlSafe.Clean(cliCompatBaseUrl); cliCompatKey = XmlSafe.Clean(cliCompatKey);
            personality = XmlSafe.Clean(personality);
            customTextBaseUrl = XmlSafe.Clean(customTextBaseUrl); customTextKey = XmlSafe.Clean(customTextKey); customTextModel = XmlSafe.Clean(customTextModel);
            customSttBaseUrl = XmlSafe.Clean(customSttBaseUrl); customSttKey = XmlSafe.Clean(customSttKey); customSttModel = XmlSafe.Clean(customSttModel);
            customTtsBaseUrl = XmlSafe.Clean(customTtsBaseUrl); customTtsKey = XmlSafe.Clean(customTtsKey);
            customTtsModel = XmlSafe.Clean(customTtsModel); customTtsVoice = XmlSafe.Clean(customTtsVoice);
            micDevice = XmlSafe.Clean(micDevice); language = XmlSafe.Clean(language);
            personaOverride = XmlSafe.Clean(personaOverride); skin = XmlSafe.Clean(skin);
            catalogCacheJson = XmlSafe.Clean(catalogCacheJson);
        }
    }
}
