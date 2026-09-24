using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;

namespace Rimling.UI
{
    // Keeps the chat window usable on top of other windows (new-game pages, storyteller page, trade, letters...).
    //
    // How RimWorld's window stack works (verified in the 1.6 decompile, Verse.WindowStack / Verse.Window):
    //  - The stack is a list sorted by WindowLayer (GameUI < Dialog < SubSuper < Super); InsertAtCorrectPositionInList
    //    puts a window after every window of the same or a lower layer. Drawing and GUI.BringWindowToFront follow
    //    this order, so a GameUI chat always lay BEHIND any page or dialog.
    //  - GetsInput(w) walks down from the top and returns false as soon as it meets a window with
    //    absorbInputAroundWindow (every Page, most dialogs) before reaching w. Clicks and key presses in such a
    //    window are then used up (Window.InnerWindowOnGUI / Notify_ClickedInsideWindow) - that was the dead chat
    //    behind the storyteller page.
    //  - Keyboard events only reach the Unity-focused window (WindowStack.focusedWindow → GUI.FocusWindow). It is set
    //    by a click into a window (only if GetsInput), by UI.FocusControl(name, window), and on Add when the new
    //    window is not below the focused one (FocusAfterInsertIfShould).
    //
    // So the chat sits on layer SubSuper: above every Page/Dialog (it receives clicks and typing while they are open),
    // below Super (float menus, tooltips, messages, the Esc menu, quit confirmations, Rimling's creature windows).
    // Nothing in vanilla uses SubSuper for real windows (only the tutorial's full-screen dimmer), and non-Dialog
    // layers do not hide the main menu (UIRoot_Entry.ShouldDoMainMenu), pause, or deselect (Window.PreOpen).
    // While one of Rimling's settings-like dialogs is open (mod settings, setup assistant, model picker, microphone
    // consent) the chat steps down to GameUI so it never covers them; afterwards it goes back up.
    internal static class Chat2_Layering
    {
        static AccessTools.FieldRef<WindowStack, List<Window>> windowsRef;
        static AccessTools.FieldRef<WindowStack, bool> reorderRef;
        static AccessTools.FieldRef<WindowStack, Window> focusedRef;
        static bool resolved, usable;

        static bool Ready()
        {
            if (resolved) return usable;
            resolved = true;
            try
            {
                windowsRef = AccessTools.FieldRefAccess<WindowStack, List<Window>>("windows");
                reorderRef = AccessTools.FieldRefAccess<WindowStack, bool>("updateInternalWindowsOrderLater");
                focusedRef = AccessTools.FieldRefAccess<WindowStack, Window>("focusedWindow");
                usable = windowsRef != null && reorderRef != null && focusedRef != null;
            }
            catch (Exception e) { usable = false; UiLog.Warn("chat layering init", e); }
            return usable;
        }

        static WindowStack Stack { get { try { return Find.WindowStack; } catch { return null; } } }

        // The window that receives keyboard events right now (null: none or unknown).
        public static Window FocusedWindow()
        {
            var st = Stack;
            if (st == null || !Ready()) return null;
            try { return focusedRef(st); } catch { return null; }
        }

        // Is `w` the keyboard-focused window? Unknown (reflection unavailable) counts as yes, which is the old behaviour.
        public static bool IsFocused(Window w)
        {
            var st = Stack;
            if (st == null || !Ready()) return true;
            try { return ReferenceEquals(focusedRef(st), w); } catch { return true; }
        }

        // Nobody really owns the keyboard: the focused window is gone, an immediate helper window (tooltip, message:
        // negative ID) or an overlay that never asks for focus (focusWhenOpened = false, e.g. Rimling's creature
        // windows). RimWorld leaves it like that when the focused window closes (TryRemove hands focus to the top
        // window, e.g. after a float menu).
        public static bool FocusIsStray()
        {
            var st = Stack;
            if (st == null || !Ready()) return false;
            try
            {
                var f = focusedRef(st);
                return f == null || f.ID < 0 || !f.focusWhenOpened || !st.IsOpen(f);
            }
            catch { return false; }
        }

        public static void Focus(Window w)
        {
            try { Stack?.Notify_ManuallySetFocus(w); } catch (Exception e) { UiLog.Warn("chat focus", e); }
        }

        // Moves an open window to another layer and re-sorts it the way WindowStack.InsertAtCorrectPositionInList does
        // (at the end of its new layer). OnGUI only (the stack iterates copies there, never the live list).
        public static bool SetLayer(Window w, WindowLayer layer)
        {
            if (w == null || w.layer == layer) return true;
            var st = Stack;
            if (st == null || !Ready()) return false;
            try
            {
                var list = windowsRef(st);
                if (list == null) return false;
                int i = list.IndexOf(w);
                if (i < 0) { w.layer = layer; return true; }
                list.RemoveAt(i);
                w.layer = layer;
                int index = 0;
                for (int k = 0; k < list.Count; k++) if (layer >= list[k].layer) index = k + 1;
                list.Insert(index, w);
                reorderRef(st) = true;
                return true;
            }
            catch (Exception e) { UiLog.Warn("chat layer", e); return false; }
        }

        // Settings-like dialogs the chat must never cover (same set the UI tools treat as sensitive).
        static bool IsSettingsLike(Window w) =>
            w is Dialog_ModSettings || w is Dialog_RimlingSetup || w is Dialog_ModelPicker || w is Dialog_MicConsent;

        public static bool AnySettingsDialogOpen()
        {
            var st = Stack;
            if (st == null) return false;
            try
            {
                for (int i = 0; i < st.Count; i++) if (IsSettingsLike(st[i])) return true;
            }
            catch { }
            return false;
        }

        // Runs an action that may open dialogs (e.g. a confirmation) and lifts every new normal window above the chat,
        // so a question the chat asked never hides behind the chat itself.
        public static void RunRaisingNewWindows(Action act, WindowLayer to = WindowLayer.Super)
        {
            var st = Stack;
            List<Window> before = null;
            try { if (st != null) before = new List<Window>(st.Windows); } catch { }
            act?.Invoke();
            if (st == null || before == null) return;
            try
            {
                var now = new List<Window>(st.Windows);
                foreach (var w in now)
                {
                    if (w == null || w.ID < 0 || before.Contains(w) || w is Window_RimlingChat) continue;
                    if (w.layer < WindowLayer.SubSuper) SetLayer(w, to);
                }
            }
            catch (Exception e) { UiLog.Warn("raise dialogs", e); }
        }

        // Adds a window the chat opens (confirmation...) directly above the chat.
        public static void AddAboveChat(Window w)
        {
            if (w == null) return;
            if (w.layer < WindowLayer.SubSuper) w.layer = WindowLayer.Super;
            Find.WindowStack?.Add(w);
        }

        // Esc/Enter that the chat does not want: hand it to the next window below that would have taken it if the chat
        // were not on top (same rule as WindowStack.Notify_PressedCancel/Accept). True if some window took it.
        public static bool PassKeyBelow(Window self, bool cancel)
        {
            var st = Stack;
            if (st == null) return false;
            try
            {
                int idx = -1;
                for (int i = st.Count - 1; i >= 0; i--) if (ReferenceEquals(st[i], self)) { idx = i; break; }
                for (int i = idx - 1; i >= 0; i--)
                {
                    var w = st[i];
                    if (w == null) continue;
                    bool wants = cancel ? w.closeOnCancel || w.forceCatchAcceptAndCancelEventEvenIfUnfocused
                                        : w.closeOnAccept || w.forceCatchAcceptAndCancelEventEvenIfUnfocused;
                    if (!wants || !st.GetsInput(w)) continue;
                    if (cancel) w.OnCancelKeyPressed(); else w.OnAcceptKeyPressed();
                    return true;
                }
            }
            catch (Exception e) { UiLog.Warn("pass key", e); }
            return false;
        }
    }
}
