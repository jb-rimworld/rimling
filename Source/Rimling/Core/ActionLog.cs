using System;
using System.Collections.Generic;

namespace Rimling.Core
{
    public sealed class ActionEntry
    {
        public int Id;
        public float RealTime;
        public string Tool;
        public string Summary;
        public List<string> Changes = new List<string>();
        public ToolTier Tier;
        public ToolCaller Caller;
        public bool Ok;
        public Action Undo;
        public string UndoLabel;
        public bool Undone;
        public bool CanUndo => Undo != null && !Undone;
    }

    // Session-only log of everything Rimling changed (not saved). Powers the UI list + undo.
    public static class ActionLog
    {
        static readonly List<ActionEntry> entries = new List<ActionEntry>();
        static int seq;
        public static event Action Changed;
        public static event Action<ActionEntry> Undone;   // main thread, after a successful undo
        public static IReadOnlyList<ActionEntry> Entries => entries;

        public static ActionEntry Record(string tool, ToolResult r, ToolTier tier, ToolCaller caller)
        {
            var e = new ActionEntry
            {
                Id = ++seq, RealTime = UnityEngine.Time.realtimeSinceStartup, Tool = tool, Summary = r?.Text ?? "",
                Changes = r?.Changes ?? new List<string>(), Tier = tier, Caller = caller, Ok = r != null && r.Ok,
                Undo = r?.Undo, UndoLabel = r?.UndoLabel
            };
            entries.Add(e);
            if (entries.Count > 150) entries.RemoveRange(0, entries.Count - 150);
            Changed?.Invoke();
            return e;
        }

        public static ActionEntry Get(int id) { foreach (var e in entries) if (e.Id == id) return e; return null; }

        // MAIN THREAD
        public static bool UndoEntry(int id, out string message)
        {
            var e = Get(id);
            if (e == null || !e.CanUndo) { message = "Nothing to undo."; return false; }
            try
            {
                e.Undo(); e.Undone = true; message = "Undone: " + e.Summary;
                Changed?.Invoke();
                try { Undone?.Invoke(e); } catch (Exception ue) { RLog.Exception("undo listener", ue); }
                return true;
            }
            catch (Exception ex) { message = "Undo failed: " + ex.Message; RLog.Exception("undo " + e.Tool, ex); return false; }
        }

        public static void Clear() { entries.Clear(); Changed?.Invoke(); }
    }
}
