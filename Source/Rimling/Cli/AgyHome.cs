using System;
using System.Collections.Generic;
using System.IO;
using Rimling.Core;

namespace Rimling.Cli
{
    // Private HOME for Antigravity (agy) so Rimling's MCP server and permissions never touch the
    // player's global agy configuration (research/cli-motors.md §C.2):
    //   <SaveData>/Rimling/agy-home/.gemini/antigravity-cli/antigravity-oauth-token -> SYMLINK to the real token
    //   <SaveData>/Rimling/agy-home/.gemini/config/mcp_config.json   (0600, fresh MCP token per session)
    //   <SaveData>/Rimling/agy-home/.gemini/antigravity-cli/settings.json (allow mcp(rimling/*), deny shell/writes/web + personal folders)
    //   <SaveData>/Rimling/agy-home/.gemini/config/hooks.json      (PreToolUse hook that refuses the built-in tools Rimling never needs)
    // The symlink is only created with the player's consent (settings.cliAgyConsent) and removed when
    // consent is withdrawn (CliModule.EnforceAgyConsent, within ~0.5 s once no agy process runs).
    // Note: agy refreshes the token through the link (writes the real file).
    public static class AgyHome
    {
        const int McpToolTimeoutSeconds = 210;
        static volatile bool linkMayExist = true;

        public static string Root => CliPaths.AgyHomeDir;
        static string UserTokenPath => Path.Combine(CliPaths.UserHome, ".gemini", "antigravity-cli", "antigravity-oauth-token");
        static string CliDir => Path.Combine(Root, ".gemini", "antigravity-cli");
        static string ConfigDir => Path.Combine(Root, ".gemini", "config");
        static string LinkPath => Path.Combine(CliDir, "antigravity-oauth-token");
        static string McpConfigPath => Path.Combine(ConfigDir, "mcp_config.json");
        static string SettingsPath => Path.Combine(CliDir, "settings.json");
        static string HooksPath => Path.Combine(ConfigDir, "hooks.json");

        // What agy's own permission check can refuse (live-checked 24.09.2026 with agy 1.2.10 in print mode):
        // - read_url(*) is refused by the deny rule ("Matches user-configured deny rule").
        // - view_file on the working folder or any other path is refused anyway (headless mode cannot ask), and agy's
        //   own folder (the one with the link to the login) is refused by a hardcoded boundary. Only agy's generated MCP
        //   tool descriptions (<HOME>/.gemini/antigravity-cli/mcp/...) are readable - the model reads them before each
        //   call_mcp_tool. A read_file(*) deny would block those too (a deny always beats a narrower allow, checked), and
        //   the model then guesses tool arguments (wrong and empty calls seen) - so there is no blanket read deny.
        //   read_file(<folder>) denies everything inside that folder (checked), so personal folders are denied by name.
        // - search_web needs no permission at all; the PreToolUse hook below refuses it (checked: "tool call denied by
        //   pre-tool hook"), together with every other built-in tool Rimling has no use for.
        static readonly string[] DeniedActions = { "command(*)", "unsandboxed(*)", "write_file(*)", "write_file(/)", "read_url(*)", "execute_url(*)" };

        // Folders (relative to the player's real home) the model must never read. Skipped when Rimling's own agy
        // folder lies inside one of them (Linux keeps RimWorld's save data under ~/.config), because the deny would
        // then also hide the MCP tool descriptions.
        static readonly string[] PersonalPlaces =
        {
            ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".docker", ".gemini", ".codex", ".claude", ".config",
            ".netrc", ".git-credentials", ".npmrc", ".pypirc", "Library/Keychains", "Documents", "Desktop", "Downloads",
            "AppData/Roaming",
        };

        // agy 1.2.10's built-in tools (its "init" event lists 57) minus the ones Rimling's flow needs or that are
        // harmless: call_mcp_tool, view_file (tool descriptions; other paths are refused above), finish, wait,
        // wait_5_seconds, list_resources/read_resource (Rimling's MCP server only), list_permissions, ask_question and
        // ask_permission (print mode refuses to ask anyway). The matcher is a regular expression over the tool name;
        // a tool added by a later agy version is not covered until it is listed here.
        const string BlockedToolsMatcher =
            "browser_.*|capture_browser_console_logs|capture_browser_screenshot|click_browser_pixel|command_status|"
            + "define_subagent|delete_knowledge|execute_browser_javascript|find_by_name|generate_image|grep_search|"
            + "invoke_subagent|list_browser_pages|list_dir|manage_inbox|manage_subagents|manage_task|"
            + "multi_replace_file_content|notebook_edit|notebook_execution|open_browser_url|read_browser_page|"
            + "read_url_content|replace_file_content|run_command|schedule|search_web|sed_file|send_command_input|"
            + "send_message|write_to_file|ask_custom_permission";
        const string HookDenyJson = "{\"decision\":\"deny\",\"reason\":\"This tool is switched off in Rimling.\"}";

        public static bool Consent => RimlingMod.Settings != null && RimlingMod.Settings.cliAgyConsent;

        // False once RemoveLink ran and Prepare has not linked again since (cheap check for the consent watcher).
        public static bool LinkMayExist => linkMayExist;

        // The player's own agy login exists (agy stores it in this file).
        public static bool UserSignedIn
        {
            get { try { return File.Exists(UserTokenPath) && new FileInfo(UserTokenPath).Length > 0; } catch (Exception) { return false; } }
        }

        public static bool Prepare(string mcpUrl, string mcpToken, out string error)
        {
            error = null;
            string name = CliKinds.DisplayName(CliKind.Antigravity);
            if (!Consent) { error = CliText.T("Rimling.Cli.Err.AgyConsent"); return false; }
            if (!UserSignedIn) { error = CliText.T("Rimling.Cli.Err.AgyNotSignedIn"); return false; }
            try
            {
                Directory.CreateDirectory(CliDir);
                Directory.CreateDirectory(ConfigDir);
                // The MCP token goes in here and the link to the player's login lives here: only with a folder that
                // nobody else can open (0700). Otherwise nothing is written and what an earlier run left is removed.
                if (!CliPosix.Chmod(Root, Convert.ToInt32("700", 8)))
                {
                    RLog.Warn("cli: could not restrict the private Antigravity folder to the current user - not writing the MCP token");
                    RemoveUnprotected();
                    error = CliText.T("Rimling.Cli.Err.AgyPrivate", name);
                    return false;
                }
                if (!File.Exists(LinkPath))
                {
                    try { File.Delete(LinkPath); } catch (Exception) { } // dangling link
                    if (!CliPosix.Symlink(UserTokenPath, LinkPath, out string linkErr) || !File.Exists(LinkPath))
                    {
                        error = CliText.T("Rimling.Cli.Err.AgyLink", name, CliErrors.Short(linkErr ?? "symlink"));
                        return false;
                    }
                    RLog.Debug("cli: agy private home linked to the player's login");
                }
                linkMayExist = true;

                // timeoutSeconds: plan cards may hold a tool call for up to 180 s (same margin as Claude's
                // MCP_TOOL_TIMEOUT / Codex's tool_timeout_sec). Checked 24.09.2026 with agy 1.2.10: numeric
                // value accepted (a string makes agy drop the whole file, so the field is parsed); the binary
                // ties it to McpClientSessionInstance.callToolTimeout. A live 180 s hold is not tested.
                var server = CliJson.Obj(
                    "disabled", false,
                    "headers", CliJson.Obj("Authorization", "Bearer " + mcpToken),
                    "serverUrl", mcpUrl,
                    "timeoutSeconds", McpToolTimeoutSeconds);
                if (!WriteSecret(McpConfigPath, CliJson.Obj("mcpServers", CliJson.Obj("rimling", server)).ToJson())
                    || !WriteSecret(SettingsPath, Permissions().ToJson())
                    || !WriteSecret(HooksPath, Hooks().ToJson()))
                {
                    RemoveUnprotected();
                    error = CliText.T("Rimling.Cli.Err.AgyPrivate", name);
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                DeleteQuietly(McpConfigPath + TmpSuffix);
                DeleteQuietly(SettingsPath + TmpSuffix);
                DeleteQuietly(HooksPath + TmpSuffix);
                error = CliText.T("Rimling.Cli.Err.AgyLink", name, CliErrors.Short(e.Message));
                return false;
            }
        }

        // Protection failed: remove the token file, half-written temp files and (when no agy runs on it) the link.
        static void RemoveUnprotected()
        {
            DeleteQuietly(McpConfigPath);
            DeleteQuietly(McpConfigPath + TmpSuffix);
            DeleteQuietly(SettingsPath + TmpSuffix);
            DeleteQuietly(HooksPath + TmpSuffix);
            if (!CliProcess.AnyLive("agy")) RemoveLink();
        }

        static JsonValue Permissions()
        {
            var deny = new List<string>(DeniedActions);
            foreach (var place in PersonalReadDenies()) deny.Add("read_file(" + place + ")");
            return CliJson.Obj("permissions", CliJson.Obj(
                "allow", CliJson.Arr("mcp(rimling/*)"),
                "deny", JsonValue.ArrayOf(deny)));
        }

        static List<string> PersonalReadDenies()
        {
            var res = new List<string>();
            string home = CliPaths.UserHome, root;
            if (string.IsNullOrEmpty(home)) return res;
            try { root = Path.GetFullPath(Root); } catch (Exception) { return res; }
            foreach (var rel in PersonalPlaces)
            {
                string p;
                try { p = Path.GetFullPath(Path.Combine(home, rel.Replace('/', Path.DirectorySeparatorChar))); }
                catch (Exception) { continue; }
                // Plain string prefix on purpose: also covers "AppData\Local" vs "AppData\LocalLow", however agy compares.
                if (root.StartsWith(p, StringComparison.OrdinalIgnoreCase)) continue;
                if (p.IndexOf('(') >= 0 || p.IndexOf(')') >= 0) continue; // would break the rule syntax
                bool exists;
                try { exists = Directory.Exists(p) || File.Exists(p); } catch (Exception) { exists = false; }
                if (exists) res.Add(p);
            }
            return res;
        }

        // Runs via "sh -c" (Windows: "cmd /c") in the hooks.json folder and answers every matching tool call with "deny".
        // POSIX form live-checked on macOS; the Windows form is not tested (if it fails, only tools Rimling never
        // needs are affected).
        static JsonValue Hooks()
        {
            string command = CliPaths.IsWindows
                ? "echo " + HookDenyJson
                : "cat >/dev/null; printf '%s\\n' '" + HookDenyJson + "'";
            var handler = CliJson.Obj("type", "command", "command", command, "timeout", 10);
            var group = CliJson.Obj("matcher", BlockedToolsMatcher, "hooks", CliJson.Arr(handler));
            return CliJson.Obj("rimling-guard", CliJson.Obj("PreToolUse", CliJson.Arr(group)));
        }

        static void DeleteQuietly(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }

        // Called when consent is off: removes only the link (never the player's real token).
        public static void RemoveLink()
        {
            if (!linkMayExist) return;
            linkMayExist = false;
            try { File.Delete(LinkPath); } catch (Exception) { }
        }

        // On quit: the MCP token is useless afterwards, but do not leave it lying around.
        public static void ScrubToken()
        {
            try
            {
                if (!File.Exists(McpConfigPath)) return;
                if (!WriteSecret(McpConfigPath, CliJson.Obj("mcpServers", JsonValue.NewObject()).ToJson())) DeleteQuietly(McpConfigPath);
            }
            catch (Exception) { DeleteQuietly(McpConfigPath); }
        }

        const string TmpSuffix = ".tmp";

        // Like McpConnectionFile: an empty temp file is restricted to the current user (0600) BEFORE the content goes
        // in, then moved into place. False (temp file removed, target untouched) when the restriction fails.
        static bool WriteSecret(string path, string content)
        {
            string tmp = path + TmpSuffix;
            try
            {
                DeleteQuietly(tmp);
                using (File.Create(tmp)) { }
                if (!CliPosix.Chmod(tmp, Convert.ToInt32("600", 8)))
                {
                    DeleteQuietly(tmp);
                    RLog.Warn("cli: could not restrict " + Path.GetFileName(path) + " to the current user - not writing it");
                    return false;
                }
                CliPaths.WriteText(tmp, content);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
                return true;
            }
            catch (Exception)
            {
                DeleteQuietly(tmp);
                throw;
            }
        }
    }
}
