using System;
using System.Collections.Generic;
using System.IO;
using Rimling.Core;

namespace Rimling.Cli
{
    // CliKind.ClaudeCompatible: the installed Claude Code program, but talking to another provider's
    // Anthropic-compatible endpoint (MiniMax, Z.ai GLM, Moonshot Kimi, DeepSeek or an address the player enters).
    // Same process, MCP wiring and turn handling as ClaudeCodeBackend; only the per-process environment differs
    // (CliCompat.ApplyEnv: ANTHROPIC_BASE_URL / ANTHROPIC_AUTH_TOKEN / ANTHROPIC_MODEL + tier models). The player's
    // Claude login and ~/.claude settings are not changed; the provider's key only travels in the child's environment.
    // Live-checked 24.09.2026 (Claude Code 2.1.173 → MiniMax, stream-json, --model "MiniMax-M3[1m]", --effort low,
    // --setting-sources "", own CLAUDE_CONFIG_DIR): one turn answered correctly. MCP wiring is the same as Claude's.
    public sealed class ClaudeCompatibleBackend : ClaudeCodeBackend
    {
        public ClaudeCompatibleBackend() : base(CliKind.ClaudeCompatible) { }

        public override bool IsReady(out string whyNot)
        {
            if (!CliCompat.Configured(RimlingMod.Settings, out whyNot)) return false;
            return BaseReady(out whyNot);
        }

        protected override void AdjustEnv(Dictionary<string, string> env, CliSessionSpec s)
        {
            CliCompat.ApplyEnv(env, RimlingMod.Settings, s.Model);
            // Own Claude Code config folder: sessions and project state of these chats stay in Rimling's folder, the
            // player's ~/.claude is not touched, and no Claude login is needed (checked 24.09.2026 with 2.1.173 against
            // MiniMax: answer OK, the key is not written into this folder).
            string dir = CliPaths.Ensure(Path.Combine(CliPaths.RimlingRoot, "claude-compat-config"));
            if (!CliPaths.IsWindows) CliPosix.Chmod(dir, Convert.ToInt32("700", 8));
            env["CLAUDE_CONFIG_DIR"] = dir;
        }

        protected override bool TrustsReportedCost => false;   // Claude's price table, not the provider's

        // API keys of these providers bill per use unless the player says it is a flat coding plan.
        public override bool BillsPerUse => RimlingMod.Settings?.cliCompatMetered ?? true;

        protected override string SessionEnvKey() => CliCompat.Fingerprint(RimlingMod.Settings);
    }
}
