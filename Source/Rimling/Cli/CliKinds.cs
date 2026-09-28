using Rimling.Core;

namespace Rimling.Cli
{
    // Static facts about the supported coding CLIs.
    // ClaudeCompatible is the Claude Code program pointed at another provider's Anthropic-compatible endpoint
    // (per-process ANTHROPIC_BASE_URL / ANTHROPIC_AUTH_TOKEN / ANTHROPIC_MODEL, see CliCompat).
    public static class CliKinds
    {
        public const string ClaudeId = "claude_code";
        public const string CodexId = "codex";
        public const string AgyId = "agy";
        public const string QwenId = "qwen_code";
        public const string CompatId = "claude_compat";

        // Every backend id this module registers (for LlmBackends.Invalidate after CLI settings changes).
        public static readonly string[] AllBackendIds = { ClaudeId, CodexId, AgyId, QwenId, CompatId };

        public static string BackendId(CliKind k)
        {
            switch (k)
            {
                case CliKind.ClaudeCode: return ClaudeId;
                case CliKind.Codex: return CodexId;
                case CliKind.QwenCode: return QwenId;
                case CliKind.ClaudeCompatible: return CompatId;
                default: return AgyId;
            }
        }

        // Kinds that run the `claude` binary.
        public static bool UsesClaudeBinary(CliKind k) => k == CliKind.ClaudeCode || k == CliKind.ClaudeCompatible;

        public static string Binary(CliKind k)
        {
            switch (k)
            {
                case CliKind.ClaudeCode:
                case CliKind.ClaudeCompatible: return "claude";
                case CliKind.Codex: return "codex";
                case CliKind.QwenCode: return "qwen";
                default: return "agy";
            }
        }

        // Private work folder name (separate for the compatible mode so its sessions never mix with Claude's).
        public static string FolderName(CliKind k)
        {
            switch (k)
            {
                case CliKind.ClaudeCode: return "claude";
                case CliKind.ClaudeCompatible: return "claude-compat";
                case CliKind.Codex: return "codex";
                case CliKind.QwenCode: return "qwen";
                default: return "agy";
            }
        }

        // Player-facing product name (translated).
        public static string DisplayName(CliKind k) => CliText.T("Rimling.Cli.Name." + k);

        // Static FALLBACK for the model used when the player did not choose one; the real default is the NEWEST model
        // the installed program offers (CliModelCatalog.ResolveModel, asked live). ("" = the CLI's own default.)
        // Full ids (aliases depend on the CLI version, see research/cli-motors.md A.5-2). Claude/Codex verified live
        // on 24.09.2026. Antigravity: the model family; the level (low/medium/high) is added from the effort
        // (CliModelCatalog.AgyModelId, `agy models` + `--effort` resolution checked live on 24.09.2026 with 1.2.10).
        // Qwen Code: the model belongs to the provider the player set up in Qwen Code itself.
        // ClaudeCompatible: the chosen provider preset's default model (CliCompat).
        public static string DefaultModel(CliKind k)
        {
            switch (k)
            {
                case CliKind.ClaudeCode: return "claude-sonnet-5-5";
                case CliKind.Codex: return "gpt-6-astra";
                case CliKind.Antigravity: return "gemini-3.8-flash";
                case CliKind.ClaudeCompatible: return CliCompat.DefaultModel(RimlingMod.Settings);
                default: return "";
            }
        }

        // Effort used when the player did not choose one ("" = leave the CLI's own default).
        // Low keeps answers quick in a running game (round 1 behaviour for Claude/Codex/agy).
        public static string DefaultEffort(CliKind k)
        {
            switch (k)
            {
                case CliKind.ClaudeCode:
                case CliKind.Codex:
                case CliKind.Antigravity: return "low";
                default: return "";
            }
        }

        // What the player would type in a terminal to sign in (shown in fallback messages).
        public static string LoginCommand(CliKind k)
        {
            switch (k)
            {
                case CliKind.ClaudeCode: return "claude auth login";
                case CliKind.Codex: return "codex login";
                case CliKind.QwenCode: return "qwen  →  /auth";
                case CliKind.ClaudeCompatible: return "claude";
                default: return "agy";
            }
        }
    }
}
