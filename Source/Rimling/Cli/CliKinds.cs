using Rimling.Core;

namespace Rimling.Cli
{
    // Static facts about the three supported coding CLIs.
    public static class CliKinds
    {
        public const string ClaudeId = "claude_code";
        public const string CodexId = "codex";
        public const string AgyId = "agy";

        public static string BackendId(CliKind k)
        {
            switch (k)
            {
                case CliKind.ClaudeCode: return ClaudeId;
                case CliKind.Codex: return CodexId;
                default: return AgyId;
            }
        }

        public static string Binary(CliKind k)
        {
            switch (k)
            {
                case CliKind.ClaudeCode: return "claude";
                case CliKind.Codex: return "codex";
                default: return "agy";
            }
        }

        public static string FolderName(CliKind k)
        {
            switch (k)
            {
                case CliKind.ClaudeCode: return "claude";
                case CliKind.Codex: return "codex";
                default: return "agy";
            }
        }

        // Player-facing product name (translated).
        public static string DisplayName(CliKind k) => CliText.T("Rimling.Cli.Name." + k);

        // Model used when the player did not choose one. Full ids (aliases depend on the CLI version,
        // see research/cli-motors.md A.5-2). All three were verified live on 24.09.2026.
        public static string DefaultModel(CliKind k)
        {
            switch (k)
            {
                case CliKind.ClaudeCode: return "claude-sonnet-5";
                case CliKind.Codex: return "gpt-5.6-luna";
                default: return "gemini-3.8-flash-low";
            }
        }

        // What the player would type in a terminal to sign in (shown in fallback messages).
        public static string LoginCommand(CliKind k)
        {
            switch (k)
            {
                case CliKind.ClaudeCode: return "claude auth login";
                case CliKind.Codex: return "codex login";
                default: return "agy";
            }
        }
    }
}
