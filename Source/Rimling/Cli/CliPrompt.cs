using System;
using System.Collections.Generic;
using System.Text;
using Rimling.Core;

namespace Rimling.Cli
{
    // Turns an LlmRequest into what a persistent CLI session needs:
    // the CLI keeps its own conversation, so each turn only carries the newest user message, plus
    // - on a fresh session: a compact replay of Rimling's saved history,
    // - when the system prompt's dynamic tail changed: the updated tail ("[Updated game context]"),
    // - for CLIs without a system-prompt option (agy): the instructions on the session's first turn.
    // A "material" system prompt change (persona/language/rules, i.e. the stable prefix) restarts the session.
    public static class CliPrompt
    {
        public static string SystemOf(LlmRequest req)
        {
            if (req?.Messages == null) return "";
            foreach (var m in req.Messages)
                if (m != null && m.Role == "system") return m.Content ?? "";
            return "";
        }

        public static string LastUserText(LlmRequest req)
        {
            if (req?.Messages == null) return null;
            for (int i = req.Messages.Count - 1; i >= 0; i--)
            {
                var m = req.Messages[i];
                if (m != null && m.Role == "user") return m.Content;
            }
            return null;
        }

        // user/assistant messages before the last user message (tool traffic and empty messages skipped).
        public static List<LlmMessage> PriorHistory(LlmRequest req)
        {
            var res = new List<LlmMessage>();
            if (req?.Messages == null) return res;
            int last = -1;
            for (int i = req.Messages.Count - 1; i >= 0; i--)
                if (req.Messages[i] != null && req.Messages[i].Role == "user") { last = i; break; }
            for (int i = 0; i < (last < 0 ? req.Messages.Count : last); i++)
            {
                var m = req.Messages[i];
                if (m == null || string.IsNullOrWhiteSpace(m.Content)) continue;
                if (m.Role == "user" || m.Role == "assistant") res.Add(m);
            }
            return res;
        }

        // Length of the common prefix, snapped back to the start of a line.
        static int StablePrefix(string a, string b)
        {
            int n = Math.Min(a.Length, b.Length), i = 0;
            while (i < n && a[i] == b[i]) i++;
            if (i == a.Length && i == b.Length) return i;
            // One text is a prefix of the other and the longer one continues on a new line: already a line boundary.
            if (i == n && (i == a.Length ? b[i] : a[i]) == '\n') return i;
            int nl = i > 0 ? a.LastIndexOf('\n', i - 1) : -1;
            return nl + 1;
        }

        // True when the session should restart because the persona/rules part changed.
        // Only the share of the SESSION's prompt that survived counts: text appended or changed at the end
        // (a growing context block) never makes a change "material", however long it gets. Comparing with the
        // current length as well would restart the session (and drop its history) once appended context
        // doubled the prompt.
        public static bool IsMaterialChange(string sessionPrompt, string current)
        {
            sessionPrompt = sessionPrompt ?? "";
            current = current ?? "";
            if (sessionPrompt == current) return false;
            if (sessionPrompt.Length == 0 || current.Length == 0) return sessionPrompt.Length != current.Length;
            int p = StablePrefix(sessionPrompt, current);
            return p < sessionPrompt.Length * 0.5;
        }

        // The part of the current system prompt that differs from what the session started with.
        public static string ContextTail(string sessionPrompt, string current)
        {
            sessionPrompt = sessionPrompt ?? "";
            current = current ?? "";
            if (sessionPrompt == current) return "";
            int p = StablePrefix(sessionPrompt, current);
            return p >= current.Length ? "" : current.Substring(p).Trim();
        }

        public static string ComposeTurn(string userText, string instructions, List<LlmMessage> history, string contextTail, EffortProfile profile = null)
        {
            var sb = new StringBuilder();
            int historyBudget = (profile ?? EffortProfile.For("medium")).HistoryCharacters;
            if (!string.IsNullOrWhiteSpace(instructions))
            {
                sb.Append("[Your instructions for this whole conversation — follow them in every reply]\n");
                sb.Append(instructions.Trim()).Append("\n[End of instructions]\n\n");
            }
            if (history != null && history.Count > 0)
            {
                var lines = new List<string>();
                int total = 0;
                bool omitted = false;
                for (int i = history.Count - 1; i >= 0; i--)
                {
                    var m = history[i];
                    string c = (m.Content ?? "").Trim().Replace("\r", "");
                    string line = (m.Role == "user" ? "Player: " : "You (Rimling): ") + c;
                    if (total + line.Length > historyBudget) { omitted = true; break; }
                    total += line.Length;
                    lines.Insert(0, line);
                }
                if (omitted)
                {
                    var archive = JsonValue.NewArray();
                    foreach (var m in history) archive.Add(ContextBudget.PublicMessage(m));
                    sb.Append("[Saved conversation exceeded the effort history budget; exact public messages are available through get_tool_result with result_id=")
                        .Append(ToolResultPages.Store(archive)).Append(". Reobserve game facts if the archive expires.]\n");
                }
                if (lines.Count > 0)
                {
                    sb.Append("[Earlier conversation with the player, for context only]\n");
                    foreach (var l in lines) sb.Append(l).Append('\n');
                    sb.Append("[End of earlier conversation]\n\n");
                }
            }
            if (!string.IsNullOrWhiteSpace(contextTail))
                sb.Append("[Updated game context]\n").Append(contextTail.Trim()).Append("\n\n");
            if (sb.Length > 0) sb.Append("[The player says]\n");
            sb.Append(userText ?? "");
            return sb.ToString();
        }
    }
}
