using System;
using Rimling.Core;
using Verse;

namespace Rimling.UI
{
    // IChatUi implementation: opens/closes the chat window. Safe to call from any thread
    // (calls from workers are moved to the main thread) and before the UI root exists.
    public sealed class ChatUiService : IChatUi
    {
        static WindowStack Stack
        {
            get { try { return Find.WindowStack; } catch { return null; } }
        }

        public bool IsOpen
        {
            get
            {
                if (!RimlingMainThread.IsMainThread) return false;
                try { return Stack?.IsOpen<Window_RimlingChat>() ?? false; } catch { return false; }
            }
        }

        public void Open()
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(Open); return; }
            try
            {
                var st = Stack;
                if (st == null || st.IsOpen<Window_RimlingChat>()) return;
                st.Add(new Window_RimlingChat());
            }
            catch (Exception e) { UiLog.Warn("open chat", e); }
        }

        public void Close()
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(Close); return; }
            try { Stack?.TryRemove(typeof(Window_RimlingChat)); } catch (Exception e) { UiLog.Warn("close chat", e); }
        }

        public void Toggle()
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(Toggle); return; }
            if (IsOpen) Close(); else Open();
        }

        public void FocusInput()
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(FocusInput); return; }
            Open();
            Window_RimlingChat.RequestFocus();
        }
    }
}
