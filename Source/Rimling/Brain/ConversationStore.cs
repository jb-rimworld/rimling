using System;
using System.Collections.Generic;
using Rimling.Core;
using Verse;

namespace Rimling.Brain
{
    // Owns the two conversations: the per-save one (GameComponent_Rimling, persisted) and the
    // in-memory one for the main menu / new-game setup. MAIN THREAD ONLY.
    //
    // Saved turn roles: user | assistant | action | event. Assistant turns may end with
    // BrainText.ActionsMarker + "...]" (the changes made in that turn) which is shown as a separate
    // action entry after a reload and gives the model a compact memory of what it did.
    internal sealed class ConversationStore
    {
        public const int MemoryCap = 12000;
        const int MaxEntries = 250;
        const int MaxMenuTurns = 120;

        // Set by the StartedNewGame patch (possibly from the long-event thread) so the menu conversation
        // can move into the colony that was just founded.
        public static volatile Game NewGameMarker;

        readonly List<ChatEntry> menuEntries = new List<ChatEntry>();
        readonly List<ChatEntry> gameEntries = new List<ChatEntry>();
        readonly List<SavedTurn> menuTurns = new List<SavedTurn>();
        string menuMemory = "";
        Game boundGame;
        GameComponent_Rimling comp;

        static readonly object MenuKey = new object();

        public bool InGame => boundGame != null && comp != null;
        public List<ChatEntry> Entries => InGame ? gameEntries : menuEntries;
        public object ContextKey => InGame ? (object)boundGame : MenuKey;

        // Re-binds to the current game (or the menu). Returns true when the active conversation changed.
        public bool Sync()
        {
            Game g;
            try
            {
                var state = Current.ProgramState;
                if (state == ProgramState.MapInitializing) return false;               // loading: keep binding
                if (state == ProgramState.Playing)
                {
                    if (LongEventHandler.AnyEventNowOrWaiting) return false;          // still finishing init
                    g = Current.Game;
                }
                else g = null;
            }
            catch { return false; }

            if (ReferenceEquals(g, boundGame)) return false;
            GameComponent_Rimling c = null;
            if (g != null)
            {
                try { c = g.GetComponent<GameComponent_Rimling>(); } catch { c = null; }
                if (c == null)
                {
                    BrainLog.Warn("nocomp", "GameComponent_Rimling missing; using the menu conversation.");
                    bool changed = boundGame != null;
                    boundGame = null; comp = null;
                    return changed;
                }
            }

            boundGame = g;
            comp = c;
            if (g == null) { SessionLog.UnbindSave(); return true; }
            SessionLog.BindSave(c.auditLineageId, Find.World?.info?.name);

            gameEntries.Clear();
            if (ReferenceEquals(NewGameMarker, g))
            {
                NewGameMarker = null;
                MigrateMenuInto(c);
            }
            if (gameEntries.Count == 0) RebuildEntries(c.history);
            return true;
        }

        // The chat from the main menu / new-game setup becomes the start of the new colony's history.
        void MigrateMenuInto(GameComponent_Rimling c)
        {
            if (c.history == null) c.history = new List<SavedTurn>();
            if (c.history.Count == 0 && menuTurns.Count > 0)
            {
                int start = Math.Max(0, menuTurns.Count - 40);
                for (int i = start; i < menuTurns.Count; i++) c.AddTurn(menuTurns[i].role, menuTurns[i].text);
                int eStart = Math.Max(0, menuEntries.Count - 80);
                for (int i = eStart; i < menuEntries.Count; i++) gameEntries.Add(menuEntries[i]);
                menuTurns.Clear();
                menuEntries.Clear();
            }
            if (string.IsNullOrEmpty(c.memory) && !string.IsNullOrEmpty(menuMemory)) c.memory = menuMemory;
        }

        void RebuildEntries(List<SavedTurn> turns)
        {
            if (turns == null) return;
            float now = RealNow();
            foreach (var t in turns)
            {
                if (t == null || string.IsNullOrEmpty(t.text)) continue;
                switch (t.role)
                {
                    case "user":
                        gameEntries.Add(new ChatEntry { Role = "user", Text = t.text, RealTime = now });
                        break;
                    case "assistant":
                    {
                        string main = t.text, acts = null;
                        int at = t.text.IndexOf(BrainText.ActionsMarker, StringComparison.Ordinal);
                        if (at >= 0)
                        {
                            main = t.text.Substring(0, at);
                            acts = t.text.Substring(at + BrainText.ActionsMarker.Length).TrimEnd(']', ' ', '\n');
                        }
                        if (!string.IsNullOrEmpty(acts)) gameEntries.Add(new ChatEntry { Role = "action", Text = acts.Replace("; ", "\n"), RealTime = now });
                        var clean = BrainText.CleanForDisplay(main);
                        if (!string.IsNullOrEmpty(clean)) gameEntries.Add(new ChatEntry { Role = "assistant", Text = clean, RealTime = now });
                        break;
                    }
                    case "action":
                        gameEntries.Add(new ChatEntry { Role = "action", Text = BrainText.CleanForDisplay(t.text), RealTime = now });
                        break;
                }
            }
            Trim(gameEntries);
        }

        public void AddEntry(ChatEntry e)
        {
            if (e == null) return;
            if (e.RealTime <= 0f) e.RealTime = RealNow();
            var list = Entries;
            list.Add(e);
            Trim(list);
        }

        public void AddTurn(string role, string text)
        {
            text = XmlSafe.Clean(text);   // the history goes into the savegame (XML)
            if (string.IsNullOrEmpty(text)) return;
            if (InGame) { comp.AddTurn(role, text); return; }
            menuTurns.Add(new SavedTurn(role, text, 0));
            if (menuTurns.Count > MaxMenuTurns) menuTurns.RemoveRange(0, menuTurns.Count - MaxMenuTurns);
        }

        public void Clear()
        {
            Entries.Clear();
            if (InGame) comp.history?.Clear();
            else menuTurns.Clear();
        }

        public string Memory
        {
            get { return (InGame ? comp.memory : menuMemory) ?? ""; }
            set
            {
                string v = XmlSafe.Clean(value ?? "");
                // Player preferences must never disappear because a newer note was appended.
                if (v.Length > MemoryCap) throw new ArgumentException("Memory is full; explicitly consolidate existing notes first.");
                if (InGame) comp.memory = v; else menuMemory = v;
            }
        }

        // Curious-mode bookkeeping lives in the save (in-game day based).
        public GameComponent_Rimling Component => InGame ? comp : null;

        // Recent turns as model messages (oldest first), bounded by count and characters.
        public List<LlmMessage> BuildHistory(int maxTurns, int maxChars)
        {
            var turns = InGame ? comp.history : menuTurns;
            var picked = new List<SavedTurn>();
            if (turns != null)
            {
                int chars = 0;
                for (int i = turns.Count - 1; i >= 0 && picked.Count < maxTurns; i--)
                {
                    var t = turns[i];
                    if (t == null || string.IsNullOrEmpty(t.text)) continue;
                    int len = Math.Min(t.text.Length, maxChars);
                    if (chars + len > maxChars && picked.Count > 0) break;
                    chars += len;
                    picked.Add(t);
                }
            }
            picked.Reverse();
            var msgs = new List<LlmMessage>();
            foreach (var t in picked)
            {
                string text = t.text;
                if (text.Length > maxChars)
                {
                    string id = ToolResultPages.Store(JsonValue.NewObject().Set("role", t.role).Set("tick", t.tick).Set("text", text));
                    int visible = Math.Max(0, maxChars - 350);
                    text = BrainText.Trunc(text, visible) + "\n[History entry compacted; full public text: get_tool_result result_id=" + id + " path=/text. Do not assume omitted instructions. Player preferences are pinned separately.]";
                }
                if (t.role == "user" || t.role == "event") Append(msgs, LlmMessage.User(text));
                else if (t.role == "assistant" || t.role == "action") Append(msgs, LlmMessage.Assistant(text));
            }
            while (msgs.Count > 0 && msgs[0].Role == "assistant") msgs.RemoveAt(0);
            return msgs;
        }

        // Appends a plain text message, merging it into the previous one when the roles match
        // (some providers reject two user or two assistant messages in a row).
        public static void Append(List<LlmMessage> msgs, LlmMessage m)
        {
            if (m == null) return;
            if (msgs.Count > 0)
            {
                var last = msgs[msgs.Count - 1];
                bool plain = (last.ToolCalls == null || last.ToolCalls.Count == 0) && (m.ToolCalls == null || m.ToolCalls.Count == 0);
                if (plain && last.Role == m.Role && (m.Role == "user" || m.Role == "assistant"))
                {
                    last.Content = (last.Content ?? "") + "\n\n" + (m.Content ?? "");
                    return;
                }
            }
            msgs.Add(m);
        }

        static void Trim(List<ChatEntry> list)
        {
            if (list.Count > MaxEntries) list.RemoveRange(0, list.Count - MaxEntries);
        }

        static float RealNow()
        {
            try { return UnityEngine.Time.realtimeSinceStartup; } catch { return 0f; }
        }
    }
}
