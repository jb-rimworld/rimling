using System;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.Voice
{
    // Hold-to-talk hotkey (KeyBindingDef "Rimling_PushToTalk", default key 0, remappable in RimWorld's
    // keyboard settings under "Rimling"). Polled from RimlingRuntime.OnUpdate via Input.GetKey, so it works in
    // the main menu and in-game, also while paused. MAIN THREAD.
    public sealed class PushToTalk
    {
        public const string DefName = "Rimling_PushToTalk";
        KeyBindingDef def;
        bool defMissing;
        bool held;          // key state last frame
        bool active;        // this press started a recording
        float lastHintAt = -100f;

        public KeyBindingDef Def
        {
            get
            {
                if (def == null && !defMissing)
                {
                    def = DefDatabase<KeyBindingDef>.GetNamedSilentFail(DefName);
                    defMissing = def == null;
                }
                return def;
            }
        }

        // Human-readable key name for hints ("0"), or "" when unbound.
        public string KeyLabel
        {
            get
            {
                try { var d = Def; return d == null || d.MainKey == KeyCode.None ? "" : d.MainKeyLabel; }
                catch { return ""; }
            }
        }

        public void Tick(VoiceService voice)
        {
            var d = Def;
            if (d == null || voice == null) return;
            bool down = IsHeld(d);
            if (down && !held) OnPress(voice);
            else if (!down && held) OnRelease(voice);
            held = down;
        }

        static bool IsHeld(KeyBindingDef d)
        {
            try
            {
                var prefs = KeyPrefs.KeyPrefsData;
                if (prefs == null || !prefs.keyPrefs.TryGetValue(d, out var data) || data == null) return false;
                return (data.keyBindingA != KeyCode.None && Input.GetKey(data.keyBindingA))
                    || (data.keyBindingB != KeyCode.None && Input.GetKey(data.keyBindingB));
            }
            catch { return false; }
        }

        static bool TypingSomewhere()
        {
            if (GUIUtility.keyboardControl != 0) return true;              // an IMGUI text field has focus
            try { return Find.WindowStack != null && Find.WindowStack.AnySearchWidgetFocused; }
            catch { return false; }
        }

        void OnPress(VoiceService voice)
        {
            active = false;
            var s = RimlingMod.Settings;
            if (s == null || !s.voiceInputEnabled) return;                  // silent: the player doesn't use voice
            if (TypingSomewhere() || voice.IsListening) return;
            if (!voice.CanListen(out var why))
            {
                float now = Time.realtimeSinceStartup;
                if (now - lastHintAt > 4f)
                {
                    lastHintAt = now;
                    VoiceFeedback.Notify(why, "question");
                }
                return;
            }
            voice.StartListening();
            active = voice.IsListening;
        }

        void OnRelease(VoiceService voice)
        {
            if (active && voice.IsListening) voice.StopListeningAndSubmit();
            active = false;
        }

        // Called when listening ends for another reason (auto-stop, cancel) so a still-held key does nothing more.
        public void Reset() { active = false; }
    }
}
