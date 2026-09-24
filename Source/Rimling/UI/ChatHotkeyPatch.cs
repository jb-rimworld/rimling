using System;
using HarmonyLib;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.UI
{
    // Toggles the chat with the "Rimling_ToggleChat" key binding (remappable in Options > Keyboard).
    // One postfix on the base UIRoot.UIRootOnGUI covers the main menu (UIRoot_Entry) and the game
    // (UIRoot_Play): both overrides call base.UIRootOnGUI() first.
    //
    // Typing never toggles the chat:
    // - RimWorld windows are Unity GUI.Window windows; they get keyboard events before the root OnGUI body
    //   runs, and a focused text field uses its key event (UnityEngine GUI.HandleTextFieldEventForDesktop),
    //   so KeyDownEvent is already false here. (Vanilla relies on this: modal dialogs such as Dialog_Rename
    //   can be typed into although WindowStack.HandleEventsHighPriority uses every key press before the
    //   window stack is drawn.)
    // - While its input has focus the chat window absorbs input, so HandleEventsHighPriority uses the key
    //   press before this postfix; InputHasLiveFocus is a last guard for the frame in which focus changes.
    // A raw "GUIUtility.keyboardControl != 0" check is deliberately NOT used: RimWorld never clears it when
    // a dialog with a text field closes (e.g. after renaming a pawn), so it would disable the key.
    [HarmonyPatch(typeof(UIRoot), nameof(UIRoot.UIRootOnGUI))]
    public static class ChatHotkeyPatch
    {
        static KeyBindingDef binding;

        // Re-resolved whenever the cached def is no longer part of the key prefs: a language switch or def
        // reload creates new def objects and rebuilds KeyPrefs, and an old reference would never fire again.
        public static KeyBindingDef Binding
        {
            get
            {
                try
                {
                    var prefs = KeyPrefs.KeyPrefsData;
                    if (binding == null || prefs == null || prefs.keyPrefs == null || !prefs.keyPrefs.ContainsKey(binding))
                        binding = DefDatabase<KeyBindingDef>.GetNamedSilentFail(ChatKeySetup.KeyName);
                }
                catch { binding = null; }
                return binding;
            }
        }

        [HarmonyPostfix]
        public static void Postfix() => Handle();

        // Also called by ChatHotkeyEarlyPatch before WindowStack.HandleEventsHighPriority, which uses every key
        // press while a page or modal dialog blocks input (Page_*, Storyteller page, ...), so the postfix alone never
        // saw the key there. A text field that has the keyboard still gets its key first (see the class comment).
        internal static void Handle()
        {
            try
            {
                var ev = Event.current;
                if (ev == null || ev.type != EventType.KeyDown || ev.keyCode == KeyCode.None) return;
                var chat = RimlingServices.Chat;
                if (chat == null) return;
                var b = Binding;
                if (b == null || !b.KeyDownEvent) return;
                if (Window_RimlingChat.InputHasLiveFocus) return;
                ev.Use();
                chat.Toggle();
                if (chat.IsOpen) chat.FocusInput();
            }
            catch (Exception e) { UiLog.Warn("hotkey", e); }
        }

        // e.g. "9" for tooltips; empty when unbound.
        public static string KeyLabel()
        {
            try
            {
                var b = Binding;
                if (b == null || b.MainKey == KeyCode.None) return "";
                return b.MainKeyLabel;
            }
            catch { return ""; }
        }
    }

    // Runs the chat key before the window stack swallows key presses for blocking windows (pages, modal dialogs),
    // so the chat key also works while such a window is open. The chat itself sits above pages (SubSuper layer).
    [HarmonyPatch(typeof(WindowStack), nameof(WindowStack.HandleEventsHighPriority))]
    public static class ChatHotkeyEarlyPatch
    {
        [HarmonyPrefix]
        public static void Prefix()
        {
            try
            {
                var ev = Event.current;
                if (ev == null || ev.type != EventType.KeyDown || ev.keyCode == KeyCode.None) return;
                // Only needed when the stack would eat the key; otherwise the UIRootOnGUI postfix handles it as before.
                var ws = Find.WindowStack;
                if (ws == null || ws.GetsInput(null)) return;
                // Rimling's own settings-like dialogs keep the old behaviour: the chat would open below them anyway.
                if (Chat2_Layering.AnySettingsDialogOpen()) return;
                ChatHotkeyPatch.Handle();
            }
            catch (Exception e) { UiLog.Warn("hotkey (early)", e); }
        }
    }
}
