using System;
using Rimling.Core;
using UnityEngine;

namespace Rimling.UI
{
    // Applies settings changes: saves to disk (debounced while typing) and drops cached chat backends
    // when connection settings change so the next message uses the new key/model/program.
    public static class SettingsApplier
    {
        static bool apiDirty, cliDirty, saveDirty;
        static float lastEdit;

        // Key, models or address of OpenRouter / the custom provider for THINKING (or the billing path) changed.
        public static void MarkApi() { apiDirty = true; saveDirty = true; lastEdit = Now; ConnectionTest.Invalidate(); }
        // Program, path or model of the subscription (CLI) path changed.
        public static void MarkCli() { cliDirty = true; saveDirty = true; lastEdit = Now; ConnectionTest.Invalidate(); }
        public static void MarkSave() { saveDirty = true; lastEdit = Now; }
        // Voice-only settings (speech/hearing provider, voice models, voice name, custom voice services): the voice
        // engines read the settings on every use, so nothing is reset and a running chat is never interrupted.
        public static void MarkVoice() { saveDirty = true; lastEdit = Now; }

        static float Now { get { try { return Time.realtimeSinceStartup; } catch { return 0f; } } }

        // Called ~every 0.5 s (UiModule) and when windows close (force).
        public static void Flush(bool force = false)
        {
            if (!apiDirty && !cliDirty && !saveDirty) return;
            if (!force && Now - lastEdit < 1.5f) return;
            try
            {
                if (apiDirty)
                {
                    LlmBackends.Invalidate("openrouter");
                    LlmBackends.Invalidate("custom");
                }
                if (cliDirty)
                {
                    LlmBackends.Invalidate("claude_code");
                    LlmBackends.Invalidate("codex");
                    LlmBackends.Invalidate("agy");
                    // Round-2 kinds (Qwen Code, Claude Code with another provider). Unknown ids are ignored; running
                    // sessions of any backend are reset below (ResetSessions) either way.
                    LlmBackends.Invalidate("qwen_code");
                    LlmBackends.Invalidate("claude_compat");
                }
                // Resetting sessions stops the running CLI program and loses its conversation. Changes to the
                // OpenRouter/custom connection don't touch the chat while Rimling thinks with a subscription
                // (e.g. an OpenRouter key added only for the voice), so only a CLI change resets then.
                var s = RimlingMod.Settings;
                bool onCli = s != null && s.billingPath == BillingPath.Cli;
                if (cliDirty || (apiDirty && !onCli))
                {
                    try { RimlingServices.Llm?.ResetSessions(); } catch (Exception e) { UiLog.Warn("reset sessions", e); }
                }
                RimlingMod.SaveSettings();
            }
            catch (Exception e) { UiLog.Warn("apply settings", e); }
            apiDirty = cliDirty = saveDirty = false;
        }
    }
}
