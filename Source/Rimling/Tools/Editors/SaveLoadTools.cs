using System;
using System.IO;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    // save_game / list_saves / load_game — the same calls the vanilla save and load dialogs use, with the same
    // limits: Commitment mode only ever saves to the game's own save and cannot load another one while it runs,
    // and an existing save is only replaced after an explicit overwrite (vanilla asks "Overwrite?").
    // Saving and loading are the player's decisions: never done by Autopilot or as a pact price.
    [RimlingToolProvider]
    public static class SaveLoadTools
    {
        public static void Register()
        {
            Kit.Reg(new ToolDef
            {
                Name = "save_game",
                Description = "Save the running game (only when the player asks for it). name: letters, digits, spaces, - and _. " +
                              "An existing save with the same name (it may belong to another colony) is only replaced with overwrite=true, and only after the player agreed to replace it. " +
                              "In Commitment mode the game can only be saved to its own save file, so the name is ignored there.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'name':{'type':'string'},'overwrite':{'type':'boolean','description':'replace an existing save with this name (only when the player agreed)'}}}"),
                Tier = ToolTier.Help, Scope = ToolScope.InGame, Mutates = true, Category = "editor",
                Preview = (ctx, a) =>
                {
                    var p = PlanSave(ctx, a);
                    if (p.Error != null) return Kit.Blocked(p.Error.Text);
                    if (p.Commitment) return Kit.T("Rimling.Editors.Save.PreviewCommitment", p.Name);
                    return p.Replaces ? Kit.T("Rimling.Editors.Save.PreviewOverwrite", p.Name) : Kit.T("Rimling.Editors.Save.Preview", p.Name);
                },
                Execute = (ctx, a) =>
                {
                    var p = PlanSave(ctx, a);
                    if (p.Error != null) return p.Error;
                    if (GameDataSaveLoader.SavingIsTemporarilyDisabled) return ToolResult.Fail("unavailable", "Saving is not possible right now (e.g. during a transition).");
                    string name = p.Name;
                    LongEventHandler.QueueLongEvent(() => GameDataSaveLoader.SaveGame(name), "SavingLongEvent", false, null);
                    string text = "Saving the game as '" + name + "'.";
                    if (p.Commitment)
                    {
                        text += " This game runs in Commitment mode, so it only saves to its own save file";
                        text += p.NameIgnored ? " (the name you gave was ignored)." : ".";
                    }
                    else if (p.Replaces) text += " The existing save with that name was replaced.";
                    return ToolResult.Success(text).WithChange(Kit.T(p.Replaces ? "Rimling.Editors.Save.DoneOverwrite" : "Rimling.Editors.Save.Done", name));
                }
            });
            Kit.Reg(new ToolDef
            {
                Name = "list_saves",
                Description = "List the player's saved games (newest first) with their last-write time.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'limit':{'type':'integer'}}}"),
                Tier = ToolTier.Observe, Scope = ToolScope.Any, Mutates = false, Category = "editor",
                Execute = (ctx, a) =>
                {
                    int limit = Math.Max(1, Math.Min(50, a.GetInt("limit", 15)));
                    var arr = JsonValue.NewArray();
                    foreach (var f in GenFilePaths.AllSavedGameFiles.OrderByDescending(f => f.LastWriteTime).Take(limit))
                        arr.Add(JsonValue.NewObject().Set("name", Path.GetFileNameWithoutExtension(f.Name)).Set("saved", f.LastWriteTime.ToString("yyyy-MM-dd HH:mm")));
                    string note = CommitmentGameRunning() ? " This game runs in Commitment mode: its own save is '" + (Current.Game.Info.permadeathModeUniqueName ?? "") + "', and no other save can be loaded while it runs." : "";
                    return ToolResult.Success(arr.Count + " save(s)." + note, arr);
                }
            });
            Kit.Reg(new ToolDef
            {
                Name = "load_game",
                Description = "Load a saved game by name (see list_saves). Only when the player explicitly asked to load it: unsaved progress of a running game is lost. " +
                              "Not possible while a Commitment-mode game runs.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'name':{'type':'string'}},'required':['name']}"),
                Tier = ToolTier.Help, Scope = ToolScope.Any, Mutates = true, Category = "editor",
                Preview = (ctx, a) =>
                {
                    var err = LoadProblem(ctx, a, out var file);
                    if (err != null) return Kit.Blocked(err.Text);
                    string name = Path.GetFileNameWithoutExtension(file.Name);
                    return GameRunning() ? Kit.T("Rimling.Editors.Load.Preview", name) : Kit.T("Rimling.Editors.Load.PreviewNoGame", name);
                },
                Execute = (ctx, a) =>
                {
                    var err = LoadProblem(ctx, a, out var file);
                    if (err != null) return err;
                    string name = Path.GetFileNameWithoutExtension(file.Name);
                    GameDataSaveLoader.CheckVersionAndLoadGame(name);
                    return ToolResult.Success("Loading '" + name + "' (call wait_until_ready).");
                }
            });
        }

        sealed class SavePlan
        {
            public string Name;
            public bool Commitment;     // Commitment (permadeath) game: always its own save
            public bool NameIgnored;    // a different name was asked for in Commitment mode
            public bool Replaces;       // an existing save with this name is replaced (overwrite=true)
            public ToolResult Error;
        }

        static SavePlan PlanSave(ToolContext ctx, JsonValue a)
        {
            var p = new SavePlan();
            p.Error = CallerBlock(ctx);
            if (p.Error != null) return p;
            var info = Current.Game?.Info;
            if (info != null && info.permadeathMode)
            {
                // Vanilla (Autosaver, "Save and quit") only ever writes permadeathModeUniqueName in this mode.
                p.Commitment = true;
                p.Name = info.permadeathModeUniqueName ?? "";
                if (p.Name.Length == 0) { p.Error = ToolResult.Fail("unavailable", "This Commitment-mode game has no save file name yet; it saves itself automatically."); return p; }
                string asked = Clean(a.GetString("name"));
                p.NameIgnored = asked.Length > 0 && !string.Equals(asked, p.Name, StringComparison.OrdinalIgnoreCase);
                return p;
            }
            p.Name = Clean(a.GetString("name"));
            if (p.Name.Length == 0) { p.Error = ToolResult.Fail("invalid_args", "Give a save name (letters, digits, spaces, - and _)."); return p; }
            string existing = ExistingSaveName(p.Name);
            if (existing != null)
            {
                if (!a.GetBool("overwrite"))
                {
                    p.Error = ToolResult.Fail("invalid_args", "A save named '" + existing + "' already exists (it may be another colony). Pick a new name, or ask the player whether to replace it and only then call again with overwrite=true.");
                    return p;
                }
                p.Name = existing;   // keep the existing file's spelling (file names are case-insensitive on most systems)
                p.Replaces = true;
            }
            return p;
        }

        static ToolResult LoadProblem(ToolContext ctx, JsonValue a, out FileInfo file)
        {
            file = null;
            var block = CallerBlock(ctx);
            if (block != null) return block;
            // Vanilla hides "Load game" while a Commitment game runs (MainMenuDrawer).
            if (CommitmentGameRunning())
                return ToolResult.Fail("not_allowed", "This game runs in Commitment mode, so no other save can be loaded while it runs (the game menu does not allow it either). The player can quit to the main menu and load a save there.");
            string name = (a.GetString("name") ?? "").Trim();
            if (name.Length == 0) return ToolResult.Fail("invalid_args", "Give the name of a save (see list_saves).");
            file = GenFilePaths.AllSavedGameFiles.FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f.Name), name, StringComparison.OrdinalIgnoreCase));
            if (file == null) return ToolResult.Fail("not_found", "No save named '" + name + "'. Use list_saves.");
            return null;
        }

        // Saving and loading only ever happen because the player asked for it: not from Autopilot (directly or in an
        // Autopilot agent turn through MCP) and not as a scheduled pact price.
        static ToolResult CallerBlock(ToolContext ctx)
        {
            if (ctx == null) return null;
            bool autopilot = ctx.Caller == ToolCaller.Autopilot || (ctx.Turn != null && ctx.Turn.Caller == ToolCaller.Autopilot);
            if (autopilot || ctx.Caller == ToolCaller.Schedule)
                return ToolResult.Fail("not_allowed", "Saving and loading games is only done when the player asks for it in the chat, never on autopilot or as a pact price.");
            return null;
        }

        static bool GameRunning()
        {
            try { return Current.ProgramState == ProgramState.Playing && Current.Game != null; } catch { return false; }
        }

        static bool CommitmentGameRunning()
        {
            try { return GameRunning() && Current.Game.Info != null && Current.Game.Info.permadeathMode; } catch { return false; }
        }

        // The existing save's name (its own spelling) when one with this name exists, else null.
        static string ExistingSaveName(string name)
        {
            var f = GenFilePaths.AllSavedGameFiles.FirstOrDefault(x => string.Equals(Path.GetFileNameWithoutExtension(x.Name), name, StringComparison.OrdinalIgnoreCase));
            if (f != null) return Path.GetFileNameWithoutExtension(f.Name);
            try { if (File.Exists(GenFilePaths.FilePathForSavedGame(name))) return name; } catch { }
            return null;
        }

        static string Clean(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            var chars = s.Trim().Where(c => char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_').ToArray();
            var r = new string(chars).Trim();
            return r.Length > 60 ? r.Substring(0, 60).Trim() : r;
        }
    }
}
