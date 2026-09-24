using System;
using Rimling.Core;

namespace Rimling.Cli
{
    // Registers the CLI service and the CLI chat backends (Claude Code, Codex, Antigravity, Qwen Code and Claude Code
    // with another provider's endpoint); kills every helper process on quit.
    [RimlingStartup(35)]
    public static class CliModule
    {
        public static CliService Service { get; private set; }
        static bool quitHooked;

        public static void Init()
        {
            CliPaths.CaptureOnMainThread();
            Service = new CliService();
            RimlingServices.Cli = Service;
            LlmBackends.Register(CliKinds.ClaudeId, () => new ClaudeCodeBackend());
            LlmBackends.Register(CliKinds.CodexId, () => new CodexBackend());
            LlmBackends.Register(CliKinds.AgyId, () => new AgyBackend());
            LlmBackends.Register(CliKinds.QwenId, () => new QwenCodeBackend());
            LlmBackends.Register(CliKinds.CompatId, () => new ClaudeCompatibleBackend());
            CliCompat.ApplyVerifiedPresets();
            if (!quitHooked)
            {
                quitHooked = true;
                RimlingRuntime.OnQuit += KillAll;
                RimlingRuntime.OnSlowUpdate += EnforceAgyConsent;
                try { AppDomain.CurrentDomain.ProcessExit += (s, e) => KillAll(); } catch (Exception) { }
            }
            // Warm the locator cache for the configured CLI (login-shell search runs on a worker).
            var st = RimlingMod.Settings;
            if (st != null && st.billingPath == BillingPath.Cli)
            {
                CliLocator.FindInBackground(st.cliKind);
                CliProcessGroup.WarmUp(); // one-time process-group launcher probe (worker thread)
                CliModelCatalog.WarmInBackground(st.cliKind); // model/effort check for the first session
            }
            if (st != null && !st.cliAgyConsent) AgyHome.RemoveLink();
        }

        public static void Shutdown() => KillAll();

        // Main thread, ~every 0.5 s. When Antigravity consent is withdrawn (by any path, mid-session too),
        // stop agy and remove the link to the player's Google login right away instead of waiting until the
        // backend is used again. The link is removed only after the agy process is gone, so agy cannot
        // refresh the login through a half-removed link. Cheap no-op once the link is gone.
        static void EnforceAgyConsent()
        {
            try
            {
                if (!AgyHome.LinkMayExist || AgyHome.Consent) return;
                if (CliProcess.AnyLive("agy"))
                {
                    LlmBackends.Invalidate(CliKinds.AgyId); // stops the process in the background
                    return;                                 // link removed on a later tick
                }
                AgyHome.RemoveLink();
                AgyHome.ScrubToken();
                RLog.Debug("cli: Antigravity consent withdrawn - private link removed");
            }
            catch (Exception e) { RLog.Exception("cli: agy consent", e); }
        }

        static void KillAll()
        {
            try { CliProcess.StopAll(250); } catch (Exception e) { RLog.Exception("cli: stop all", e); }
            try { AgyHome.ScrubToken(); } catch (Exception) { }
        }
    }
}
