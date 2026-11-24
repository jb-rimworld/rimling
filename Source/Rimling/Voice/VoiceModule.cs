using System;
using System.Threading.Tasks;
using Rimling.Core;
using Verse;

namespace Rimling.Voice
{
    // Entry point of the Voice module (started by RimlingBootstrap after defs are loaded).
    // Registers RimlingServices.Voice, hooks the per-frame update, localizes and wires the push-to-talk key.
    [RimlingStartup(40)]
    public static class VoiceModule
    {
        public static VoiceService Service { get; private set; }
        static LoadedLanguage keysAppliedFor;   // language the key-binding labels were last set for

        public static void Init()
        {
            SystemTts.DetectPlatform();
            Service = new VoiceService();
            RimlingServices.Voice = Service;
            DisableMicOnMac();
            RimlingRuntime.OnUpdate += OnUpdate;
            RimlingRuntime.OnSlowUpdate += OnSlowUpdate;
            try { keysAppliedFor = LanguageDatabase.activeLanguage; SetupKeyBindings(); }
            catch (Exception e) { VoiceLog.Exception("keys", "push-to-talk key setup", e); }
            try
            {
                // Warm the macOS voice list in the background when the free system voice may be used.
                var s = RimlingMod.Settings;
                if (s != null && s.voiceOutput == VoiceOutput.Speech && SystemTts.Os == SystemTts.HostOs.Mac
                    && VoiceEngines.SpeechRoute(s, out _) == VoiceRoute.System)
                    Task.Run(() => SystemTts.Prefetch());
            }
            catch { }
            VoiceStatus.LogStartup(RimlingMod.Settings);
            VoiceLog.Debug("voice module ready (" + SystemTts.Os + ")");
        }

        // Round 2: no microphone on macOS. A voice-input switch saved in an earlier version is turned off, so
        // every "is voice input on?" check agrees with the platform (the consent stays, it does no harm).
        static void DisableMicOnMac()
        {
            try
            {
                var s = RimlingMod.Settings;
                if (VoiceService.MicSupported || s == null || !s.voiceInputEnabled) return;
                s.voiceInputEnabled = false;
                RimlingMod.SaveSettings();
                RLog.Msg("[Voice] voice input switched off: " + (VoiceService.MicBlockedByGameEngine ? "this game version has no microphone support" : "there is no microphone support on macOS"));
            }
            catch (Exception e) { VoiceLog.Exception("mac-mic", "switching voice input off on macOS", e); }
        }

        public static void Shutdown()
        {
            RimlingRuntime.OnUpdate -= OnUpdate;
            RimlingRuntime.OnSlowUpdate -= OnSlowUpdate;
            try { Service?.Shutdown(); } catch (Exception e) { VoiceLog.Exception("shutdown", "voice shutdown", e); }
        }

        static void OnUpdate() => Service?.Tick();

        static void OnSlowUpdate()
        {
            EnsureKeyBindings();   // after a language switch the defs come back from XML: English labels, no conflict links
            Service?.SlowTick();
        }

        // MAIN THREAD. One reference compare when nothing changed.
        static void EnsureKeyBindings()
        {
            try
            {
                var lang = LanguageDatabase.activeLanguage;
                if (lang == null || ReferenceEquals(lang, keysAppliedFor)) return;
                if (LongEventHandler.AnyEventNowOrWaiting) return;   // defs may be reloading right now
                keysAppliedFor = lang;
                SetupKeyBindings();
            }
            catch (Exception e) { VoiceLog.Exception("keys", "push-to-talk key setup", e); }
        }

        // Labels come from Keyed translations so German players see German in the key-binding menu (Def XML
        // only carries English). Our category is also added to the vanilla categories' conflict lists so a key
        // clash is detected in both directions.
        static void SetupKeyBindings()
        {
            var cat = DefDatabase<KeyBindingCategoryDef>.GetNamedSilentFail("Rimling");
            if (cat != null)
            {
                if ("Rimling.Voice.KeyCategoryLabel".CanTranslate()) cat.label = "Rimling.Voice.KeyCategoryLabel".Translate();
                if ("Rimling.Voice.KeyCategoryDesc".CanTranslate()) cat.description = "Rimling.Voice.KeyCategoryDesc".Translate();
                cat.ClearCachedData();
                foreach (var name in new[] { "Game", "GameMapCamera", "MainTabs", "SelectionMisc", "Development" })
                {
                    var other = DefDatabase<KeyBindingCategoryDef>.GetNamedSilentFail(name);
                    if (other != null && other != cat && other.checkForConflicts != null && !other.checkForConflicts.Contains(cat)) other.checkForConflicts.Add(cat);
                }
            }
            var key = DefDatabase<KeyBindingDef>.GetNamedSilentFail(PushToTalk.DefName);
            if (key != null)
            {
                // RimWorld's keyboard menu lists every binding (devModeOnly is not filtered there), so on macOS the
                // label says that the key does nothing on this platform.
                bool mac = !VoiceService.MicSupported;
                string noMic = VoiceService.MicBlockedByGameEngine ? "Engine" : "Mac";
                string labelKey = mac ? "Rimling.Voice.PushToTalkLabel" + noMic : "Rimling.Voice.PushToTalkLabel";
                string descKey = mac ? "Rimling.Voice.PushToTalkDesc" + noMic : "Rimling.Voice.PushToTalkDesc";
                if (labelKey.CanTranslate()) key.label = labelKey.Translate();
                if (descKey.CanTranslate()) key.description = descKey.Translate();
                key.ClearCachedData();
            }
            else VoiceLog.Warn("keys-missing", "KeyBindingDef " + PushToTalk.DefName + " not found – push-to-talk disabled");
        }
    }
}
