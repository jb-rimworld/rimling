using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.UI
{
    // Who really made a change in the "What Rimling did" list. When Rimling thinks with a subscription (CLI), the
    // CLI program calls Rimling's tools through the in-game MCP server, so those changes are recorded with
    // ToolCaller.Mcp, the same as changes of a genuinely outside program. MCP calls that arrive while a Brain CLI
    // turn is running are bound to that turn (AgentTurnContext), so a change recorded while such a turn is current
    // belongs to Rimling itself (or its autopilot). Entries are classified the moment they are recorded
    // (ActionLog.Changed is raised on the main thread right after ActionLog.Record).
    public static class ActionAttribution
    {
        static readonly Dictionary<int, ToolCaller> ownTurn = new Dictionary<int, ToolCaller>();
        static int lastSeenId;
        static bool subscribed;

        public static void Init()
        {
            if (subscribed) return;
            subscribed = true;
            var list = ActionLog.Entries;
            if (list.Count > 0) lastSeenId = list[list.Count - 1].Id;   // older entries: nothing known about them
            ActionLog.Changed += OnChanged;
        }

        public static void Shutdown()
        {
            if (!subscribed) return;
            subscribed = false;
            ActionLog.Changed -= OnChanged;
        }

        static void OnChanged()
        {
            try
            {
                var list = ActionLog.Entries;
                int n = list.Count;
                if (n == 0 || list[n - 1].Id <= lastSeenId) return;   // undo or no new entry
                var turn = AgentTurnContext.Current;
                for (int i = n - 1; i >= 0; i--)
                {
                    var e = list[i];
                    if (e.Id <= lastSeenId) break;
                    if (e.Caller == ToolCaller.Mcp && turn != null) ownTurn[e.Id] = turn.Caller;
                }
                lastSeenId = list[n - 1].Id;
                if (ownTurn.Count > 400)
                {
                    int oldest = list[0].Id;
                    var drop = new List<int>();
                    foreach (var id in ownTurn.Keys) if (id < oldest) drop.Add(id);
                    foreach (var id in drop) ownTurn.Remove(id);
                }
            }
            catch (Exception e) { UiLog.Warn("action attribution", e); }
        }

        // The caller to show for an entry.
        public static ToolCaller Of(ActionEntry e)
        {
            if (e == null) return ToolCaller.Brain;
            if (e.Caller == ToolCaller.Mcp && ownTurn.TryGetValue(e.Id, out var c)) return c;
            return e.Caller;
        }
    }
}
