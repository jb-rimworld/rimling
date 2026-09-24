using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace Rimling.Core
{
    public enum BillingPath { None, OpenRouter, Cli, Custom }
    public enum CliKind { ClaudeCode, Codex, Antigravity }
    public enum ModelTier { Thrifty, Balanced, Best }
    public enum SpeechProvider { Auto, OpenRouter, Custom, System, Off }   // TTS source; Auto follows billing path
    public enum HearingProvider { Auto, OpenRouter, Custom, Off }          // STT source
    public enum VoiceOutput { Off, Babble, Speech }
    public enum CompanionMode { OnDemand, Curious, Random, Autopilot }
    public enum ConfirmMode { AskFirst, JustDoIt }

    public class RimlingSettings : ModSettings
    {
        // ---- setup ----
        public bool firstRunDone = false;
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
        public string cliModel = "";                  // "" = CLI default
        public bool cliAgyConsent = false;            // Antigravity needs a private HOME that links the user's Google login (experimental)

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
        public float autopilotSeconds = 90f;
        public bool autopilotPauseOnThreat = true;
        public float autopilotCapUsdPerHour = 1.00f;
        public ConfirmMode confirmMode = ConfirmMode.AskFirst;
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

        // ---- caches (not user facing) ----
        public string catalogCacheJson = "";
        public long catalogCachedAtUnix = 0;

        public bool HasChatBackendConfigured()
        {
            switch (billingPath)
            {
                case BillingPath.OpenRouter: return !string.IsNullOrEmpty(openRouterKey);
                case BillingPath.Cli: return true;
                case BillingPath.Custom: return !string.IsNullOrEmpty(customTextBaseUrl) && !string.IsNullOrEmpty(customTextModel);
                default: return false;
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
            Scribe_Values.Look(ref firstRunDone, "firstRunDone", false);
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
            Scribe_Values.Look(ref autopilotPauseOnThreat, "autopilotPauseOnThreat", true);
            Scribe_Values.Look(ref autopilotCapUsdPerHour, "autopilotCapUsdPerHour", 1f);
            Scribe_Values.Look(ref confirmMode, "confirmMode", ConfirmMode.AskFirst);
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
            Scribe_Values.Look(ref catalogCacheJson, "catalogCacheJson", "");
            Scribe_Values.Look(ref catalogCachedAtUnix, "catalogCachedAtUnix", 0L);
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
