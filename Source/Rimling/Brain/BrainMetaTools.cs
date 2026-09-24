using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Brain
{
    // Meta tools owned by the Brain: long-term notes the model keeps for the player.
    // Notes live in the save (GameComponent_Rimling.memory) in a colony, or in memory in the main menu,
    // capped at 2000 characters (the newest notes are kept).
    [RimlingToolProvider]
    public static class BrainMetaTools
    {
        const int MaxNoteChars = 500;

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "remember",
                Category = "meta",
                Description = "Save a short lasting note about the player's wishes or an important fact (e.g. \"Player wants no cannibalism\", " +
                              "\"Engie is the favourite colonist\"). Saved notes are shown to you in [CONTEXT] in every later turn. " +
                              "Set replace=true to overwrite ALL notes with this text (use it to remove outdated notes; include everything that should stay).",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                                   "\"note\":{\"type\":\"string\",\"description\":\"The note, one short sentence. With replace=true: the complete new notes.\"}," +
                                   "\"replace\":{\"type\":\"boolean\",\"description\":\"Overwrite all notes instead of adding one.\"}}," +
                                   "\"required\":[\"note\"]}",
                Tier = ToolTier.Observe,
                Scope = ToolScope.Any,
                Mutates = false,
                Execute = Remember
            });
            ToolRegistry.Register(new ToolDef
            {
                Name = "get_memory",
                Category = "meta",
                Description = "Read all notes you saved with remember (they are also summarised in [CONTEXT]).",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{}}",
                Tier = ToolTier.Observe,
                Scope = ToolScope.Any,
                Mutates = false,
                Execute = GetMemory
            });
        }

        static ConversationStore Store => BrainModule.Service?.Store;

        static ToolResult Remember(ToolContext ctx, JsonValue args)
        {
            var store = Store;
            if (store == null) return ToolResult.Fail("unavailable", "Memory is not available right now.");
            string note = (args?.GetString("note") ?? "").Replace("\r", "").Trim();
            bool replace = args != null && args.GetBool("replace");
            if (note.Length == 0 && !replace) return ToolResult.Fail("invalid_args", "note must not be empty.");

            string result;
            if (replace)
            {
                result = ConversationStore.CapMemory(note);
            }
            else
            {
                note = BrainText.OneLine(note, MaxNoteChars);
                string current = store.Memory ?? "";
                var lines = new List<string>(current.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries));
                string line = "- " + note.TrimStart('-', ' ');
                foreach (var l in lines)
                    if (string.Equals(l.Trim(), line, StringComparison.OrdinalIgnoreCase))
                        return ToolResult.Success("Already saved.", Notes(current));
                lines.Add(line);
                result = ConversationStore.CapMemory(string.Join("\n", lines.ToArray()));
            }
            store.Memory = result;
            string final = store.Memory;
            return ToolResult.Success(replace ? "Notes replaced (" + final.Length + " chars)." : "Saved. Notes now " + final.Length + "/" + ConversationStore.MemoryCap + " chars.", Notes(final));
        }

        static ToolResult GetMemory(ToolContext ctx, JsonValue args)
        {
            var store = Store;
            if (store == null) return ToolResult.Fail("unavailable", "Memory is not available right now.");
            string mem = store.Memory ?? "";
            if (mem.Trim().Length == 0) return ToolResult.Success("No notes saved yet.", Notes(""));
            return ToolResult.Success(mem, Notes(mem));
        }

        static JsonValue Notes(string text) => JsonValue.NewObject().Set("notes", text ?? "").Set("chars", (text ?? "").Length).Set("cap", ConversationStore.MemoryCap);
    }
}
