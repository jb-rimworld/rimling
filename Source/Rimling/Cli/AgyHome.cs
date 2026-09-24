using System;
using System.IO;
using Rimling.Core;

namespace Rimling.Cli
{
    // Private HOME for Antigravity (agy) so Rimling's MCP server and permissions never touch the
    // player's global agy configuration (research/cli-motors.md §C.2):
    //   <SaveData>/Rimling/agy-home/.gemini/antigravity-cli/antigravity-oauth-token -> SYMLINK to the real token
    //   <SaveData>/Rimling/agy-home/.gemini/config/mcp_config.json   (0600, fresh MCP token per session)
    //   <SaveData>/Rimling/agy-home/.gemini/antigravity-cli/settings.json (allow mcp(rimling/*), deny shell/files/web)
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
                CliPosix.Chmod(Root, Convert.ToInt32("700", 8));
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
                WriteSecret(McpConfigPath, CliJson.Obj("mcpServers", CliJson.Obj("rimling", server)).ToJson());
                var perms = CliJson.Obj("permissions", CliJson.Obj(
                    "allow", CliJson.Arr("mcp(rimling/*)"),
                    "deny", CliJson.Arr("command(*)", "write_file(*)", "read_url(*)", "execute_url(*)")));
                WriteSecret(SettingsPath, perms.ToJson());
                return true;
            }
            catch (Exception e)
            {
                error = CliText.T("Rimling.Cli.Err.AgyLink", name, CliErrors.Short(e.Message));
                return false;
            }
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
                WriteSecret(McpConfigPath, CliJson.Obj("mcpServers", JsonValue.NewObject()).ToJson());
            }
            catch (Exception) { }
        }

        static void WriteSecret(string path, string content)
        {
            if (!File.Exists(path)) CliPaths.WriteText(path, "");
            CliPosix.Chmod(path, Convert.ToInt32("600", 8));
            CliPaths.WriteText(path, content);
        }
    }
}
