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

        public static void MarkApi() { apiDirty = true; saveDirty = true; lastEdit = Now; }
        public static void MarkCli() { cliDirty = true; saveDirty = true; lastEdit = Now; }
        public static void MarkSave() { saveDirty = true; lastEdit = Now; }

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
                }
                if (apiDirty || cliDirty)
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
