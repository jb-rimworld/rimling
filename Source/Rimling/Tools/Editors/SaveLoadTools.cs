using System;
using System.IO;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    // save_game / list_saves / load_game — the same calls the vanilla save and load dialogs use.
    [RimlingToolProvider]
    public static class SaveLoadTools
    {
        public static void Register()
        {
            Kit.Reg(new ToolDef
            {
                Name = "save_game",
                Description = "Save the running game under a name (letters, digits, spaces, - and _). Overwrites a save with the same name.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'name':{'type':'string'}},'required':['name']}"),
                Tier = ToolTier.Help, Scope = ToolScope.InGame, Mutates = true, Category = "editor",
                Preview = (ctx, a) => Kit.T("Rimling.Editors.Save.Preview", Clean(a.GetString("name"))),
                Execute = (ctx, a) =>
                {
                    string name = Clean(a.GetString("name"));
                    if (name.Length == 0) return ToolResult.Fail("invalid_args", "Give a save name.");
                    if (GameDataSaveLoader.SavingIsTemporarilyDisabled) return ToolResult.Fail("unavailable", "Saving is not possible right now (e.g. during a transition).");
                    LongEventHandler.QueueLongEvent(() => GameDataSaveLoader.SaveGame(name), "SavingLongEvent", false, null);
                    return ToolResult.Success("Saving the game as '" + name + "'.").WithChange(Kit.T("Rimling.Editors.Save.Done", name));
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
                    return ToolResult.Success(arr.Count + " save(s).", arr);
                }
            });
            Kit.Reg(new ToolDef
            {
                Name = "load_game",
                Description = "Load a saved game by name (see list_saves). Unsaved progress of a running game is lost, so only do this when the player asked for it.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'name':{'type':'string'}},'required':['name']}"),
                Tier = ToolTier.Help, Scope = ToolScope.Any, Mutates = true, Category = "editor",
                Preview = (ctx, a) => Kit.T("Rimling.Editors.Load.Preview", a.GetString("name") ?? ""),
                Execute = (ctx, a) =>
                {
                    string name = (a.GetString("name") ?? "").Trim();
                    var file = GenFilePaths.AllSavedGameFiles.FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f.Name), name, StringComparison.OrdinalIgnoreCase));
                    if (file == null) return ToolResult.Fail("not_found", "No save named '" + name + "'. Use list_saves.");
                    GameDataSaveLoader.CheckVersionAndLoadGame(Path.GetFileNameWithoutExtension(file.Name));
                    return ToolResult.Success("Loading '" + Path.GetFileNameWithoutExtension(file.Name) + "' (call wait_until_ready).");
                }
            });
        }

        static string Clean(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            var chars = s.Trim().Where(c => char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_').ToArray();
            var r = new string(chars).Trim();
            return r.Length > 60 ? r.Substring(0, 60) : r;
        }
    }
}
