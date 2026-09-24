using System;
using HarmonyLib;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.Voice
{
    // Hold-to-talk hotkey (KeyBindingDef "Rimling_PushToTalk", default key 0, remappable in RimWorld's
    // keyboard settings under "Rimling"). Polled from RimlingRuntime.OnUpdate via Input.GetKey, so it works in
    // the main menu and in-game, also while paused. MAIN THREAD. Switched off completely on macOS (no microphone).
    //
    // Typing never starts a recording. A raw "GUIUtility.keyboardControl != 0" check is NOT used: RimWorld
    // never clears it when a window with a text field closes (e.g. after renaming a pawn), which would switch
    // push-to-talk off until something else took the focus. Instead the key's own GUI event is watched
    // (PushToTalkKeyEventPatch): a focused text field uses the KeyDown event of every key typed into it, and
    // windows receive keyboard events before the UI root body runs. So a press whose KeyDown event arrives
    // already used went into a text field, one that arrives unused did not. The decision waits for that
    // event (it is dispatched in OnGUI, after this frame's Update).
    public sealed class PushToTalk
    {
        public const string DefName = "Rimling_PushToTalk";
        const int MaxEventWaitFrames = 2;   // no GUI event by then (e.g. a mouse button binding): not typing

        static KeyBindingDef def;
        static int keyEventFrame = -100;    // frame of the last GUI event of a bound key
        static bool keyEventUsed;           // that event had already been used (by a focused text field)

        bool held;          // key state last frame
        bool active;        // this press started a recording
        bool pending;       // pressed, waiting for the key's GUI event
        int pressFrame;
        float lastHintAt = -100f;

        // Re-resolved whenever the cached def is no longer part of the key prefs: a language switch or def
        // reload creates new def objects and rebuilds KeyPrefs, and an old reference would never fire again.
        public KeyBindingDef Def => Resolve();

        static KeyBindingDef Resolve()
        {
            try
            {
                var prefs = KeyPrefs.KeyPrefsData;
                if (def == null || prefs == null || prefs.keyPrefs == null || !prefs.keyPrefs.ContainsKey(def))
                    def = DefDatabase<KeyBindingDef>.GetNamedSilentFail(DefName);
            }
            catch { def = null; }
            return def;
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
            // No microphone on macOS (round 2): the key does nothing there, not even a hint.
            if (!VoiceService.MicSupported) { held = false; pending = false; active = false; return; }
            var d = Def;
            if (d == null || voice == null) { held = false; pending = false; return; }
            bool down = IsHeld(d);
            if (down && !held) { pending = true; pressFrame = Time.frameCount; }
            else if (!down && held) { pending = false; OnRelease(voice); }
            held = down;
            if (pending && down) TryResolvePress(voice);
        }

        void TryResolvePress(VoiceService voice)
        {
            bool seen = keyEventFrame >= pressFrame - 1;
            if (!seen && Time.frameCount - pressFrame < MaxEventWaitFrames) return;
            pending = false;
            if (seen && keyEventUsed) return;   // the key went into a text field: the player is typing
            OnPress(voice);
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

        // Called from the UI root before its body runs, for every key event (KeyDown or already used).
        internal static void NoteKeyEvent(KeyCode key, bool used)
        {
            var d = def;
            if (d == null) return;
            var prefs = KeyPrefs.KeyPrefsData;
            if (prefs == null || prefs.keyPrefs == null || !prefs.keyPrefs.TryGetValue(d, out var data) || data == null) return;
            if (key != data.keyBindingA && key != data.keyBindingB) return;
            int frame = Time.frameCount;
            // Several events per press are possible (key code event + character event, key repeat):
            // one used event in the frame marks the press as typing.
            if (frame != keyEventFrame) { keyEventFrame = frame; keyEventUsed = used; }
            else if (used) keyEventUsed = true;
        }

        void OnPress(VoiceService voice)
        {
            active = false;
            var s = RimlingMod.Settings;
            if (s == null || !s.voiceInputEnabled) return;                  // silent: the player doesn't use voice
            if (voice.IsListening) return;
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
        public void Reset() { active = false; pending = false; }
    }

    // Records whether the push-to-talk key's GUI event reached the UI root unused (see PushToTalk). A prefix on
    // the base UIRoot.UIRootOnGUI covers the main menu (UIRoot_Entry) and the game (UIRoot_Play): both overrides
    // call it first. As a prefix it runs before WindowStack.HandleEventsHighPriority, which uses every key press
    // while a modal dialog is open, so a used event here means a window (a focused text field) took the key.
    [HarmonyPatch(typeof(UIRoot), nameof(UIRoot.UIRootOnGUI))]
    internal static class PushToTalkKeyEventPatch
    {
        [HarmonyPrefix]
        static void Prefix()
        {
            try
            {
                var ev = Event.current;
                if (ev == null) return;
                var type = ev.type;
                if (type != EventType.KeyDown && type != EventType.Used) return;
                var key = ev.keyCode;
                if (key == KeyCode.None) return;
                PushToTalk.NoteKeyEvent(key, type == EventType.Used);
            }
            catch { }
        }
    }
}
