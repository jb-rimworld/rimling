using System;
using System.Collections.Generic;
using Verse;

namespace Rimling.Core
{
    public sealed class ActionEntry
    {
        public int Id;
        public float RealTime;
        public string Tool;
        public string Summary;               // player-facing headline (localized change line; English tool text only as a fallback)
        public string ModelText;             // the tool's own result text (English, written for the model)
        public List<string> Changes = new List<string>();
        public ToolTier Tier;
        public ToolCaller Caller;
        public int TurnId;                   // AgentTurn.TurnId of the Brain CLI turn that made it (0 = none / external client)
        public ToolCaller TurnCaller;        // that turn's caller (Brain or Autopilot); only meaningful when TurnId != 0
        public bool Ok;
        public Action Undo;
        public string UndoLabel;
        public bool Undone;
        public bool CanUndo => Undo != null && !Undone;
    }

    // Session-only log of everything Rimling changed (not saved). Powers the UI list + undo. MAIN THREAD.
    public static class ActionLog
    {
        static readonly List<ActionEntry> entries = new List<ActionEntry>();
        static int seq;
        public static event Action Changed;
        public static event Action<ActionEntry> Undone;   // main thread, after a successful undo
        public static IReadOnlyList<ActionEntry> Entries => entries;

        public static ActionEntry Record(string tool, ToolResult r, ToolTier tier, ToolCaller caller, AgentTurn turn = null)
        {
            var changes = r?.Changes ?? new List<string>();
            var e = new ActionEntry
            {
                Id = ++seq, RealTime = UnityEngine.Time.realtimeSinceStartup, Tool = tool,
                Summary = PlayerTitle(r, changes), ModelText = r?.Text ?? "",
                Changes = changes, Tier = tier, Caller = caller, TurnId = turn?.TurnId ?? 0, TurnCaller = turn != null ? turn.Caller : caller, Ok = r != null && r.Ok,
                Undo = r?.Undo, UndoLabel = r?.UndoLabel
            };
            entries.Add(e);
            if (entries.Count > 150) entries.RemoveRange(0, entries.Count - 150);
            Changed?.Invoke();
            return e;
        }

        // The tools' change lines are translated for the player; their result text is English for the model and is
        // only used when a tool reported no change line.
        static string PlayerTitle(ToolResult r, List<string> changes)
        {
            int n = 0;
            string first = null;
            foreach (var c in changes)
            {
                if (string.IsNullOrWhiteSpace(c)) continue;
                n++;
                if (first == null) first = c.Trim();
            }
            if (n == 1) return first;
            if (n > 1)
            {
                try { return "Rimling.ActionLog.ManyChanges".Translate(n).Resolve(); }
                catch { return first; }
            }
            return r?.Text ?? "";
        }

        public static ActionEntry Get(int id) { foreach (var e in entries) if (e.Id == id) return e; return null; }

        // MAIN THREAD. message: player-facing (translated); on failure the plain reason, without an English prefix.
        public static bool UndoEntry(int id, out string message)
        {
            var e = Get(id);
            if (e == null || !e.CanUndo) { message = Tr("Rimling.ActionLog.NothingToUndo"); return false; }
            try
            {
                e.Undo(); e.Undone = true;
                message = Tr("Rimling.ActionLog.Undone", e.Summary ?? e.Tool);
                Changed?.Invoke();
                try { Undone?.Invoke(e); } catch (Exception ue) { RLog.Exception("undo listener", ue); }
                return true;
            }
            catch (Exception ex) { message = ex.Message; RLog.Exception("undo " + e.Tool, ex); return false; }
        }

        static string Tr(string key, params NamedArgument[] args)
        {
            try { return (args == null || args.Length == 0 ? key.Translate() : key.Translate(args)).Resolve(); }
            catch { return key; }
        }

        public static void Clear() { entries.Clear(); Changed?.Invoke(); }
    }
}
