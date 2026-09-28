using Rimling.Core;

namespace Rimling.Cli
{
    public sealed class CliSessionSpec
    {
        public string Exe, WorkDir, Model, Effort, SessionEffort, McpUrl, McpToken, SystemPrompt;
        public EffortProfile Profile = EffortProfile.For("medium");
        public string EnvKey = "";      // provider settings fingerprint (no secrets in clear)
        // Changing any of these needs a new process. (In memory only; contains the MCP token.)
        // The permission level is part of the signature: CLIs fetch the tool list once per session,
        // so a changed tier restarts the session and the CLI sees the new tools.
        public string Signature => ConversationKey + "\n" + SessionEffort + "\n" + McpUrl + "\n" + McpToken + "\n" + TierKey();
        static string TierKey()
        {
            var st = RimlingMod.Settings;
            return st == null ? "" : ((int)st.maxTier) + (st.allowDestructive ? "d" : "");
        }
        // Changing these starts a new CLI conversation (no resume).
        public string ConversationKey => Exe + "\n" + Model + "\n" + EnvKey;
    }

}
