using System;
using System.Collections.Generic;
using UnityEngine;

namespace Rimling.Core
{
    public enum CliState
    {
        Unknown,         // not looked at yet (treated as usable: nothing is known against it)
        Ready,           // program found and signed in (or sign-in state cannot be read)
        ProgramMissing,  // the program was not found on this computer
        NotLoggedIn,     // found, but not signed in
        NeedsKey,        // Claude Code with another provider: address or key missing
        NeedsConsent     // Antigravity: the player's OK is missing
    }

    // The last known state of the command-line program behind the subscription path. Filled whenever something
    // detected the program (settings, setup assistant, the throttled Touch below); read from any thread by
    // RimlingSettings.HasChatBackendConfigured and the status lines, so a missing program or a missing login is no
    // longer reported as "connected". Detecting spawns the program, so Touch only runs while a window that shows
    // the status is being drawn, and re-checks a bad state at most every 20 seconds.
    public static class CliHealth
    {
        static readonly Dictionary<CliKind, CliStatus> status = new Dictionary<CliKind, CliStatus>();
        static readonly Dictionary<CliKind, float> checkedAt = new Dictionary<CliKind, float>();
        static readonly HashSet<CliKind> busy = new HashSet<CliKind>();
        static readonly object gate = new object();
        const float RecheckSeconds = 20f;

        static float Now { get { try { return Time.realtimeSinceStartup; } catch { return 0f; } } }

        public static CliStatus Get(CliKind kind) { lock (gate) return status.TryGetValue(kind, out var st) ? st : null; }

        public static void Set(CliStatus st)
        {
            if (st == null) return;
            lock (gate) { status[st.Kind] = st; checkedAt[st.Kind] = Now; busy.Remove(st.Kind); }
        }

        // Another place (the settings tab) started a detection: Touch must not start a second one.
        public static void SetBusy(CliKind kind, bool value)
        {
            lock (gate) { if (value) busy.Add(kind); else busy.Remove(kind); }
        }

        public static bool IsChecking(CliKind kind) { lock (gate) return busy.Contains(kind); }

        public static CliState StateFor(RimlingSettings s)
        {
            if (s == null) return CliState.Unknown;
            var k = s.cliKind;
            var st = Get(k);
            if (st != null && !st.Found) return CliState.ProgramMissing;
            if (k == CliKind.ClaudeCompatible && (string.IsNullOrEmpty(CliCompatPresets.EffectiveBaseUrl(s)) || string.IsNullOrWhiteSpace(s.cliCompatKey))) return CliState.NeedsKey;
            if (k == CliKind.Antigravity && !s.cliAgyConsent) return CliState.NeedsConsent;
            if (st == null) return CliState.Unknown;
            // Claude Code with another provider signs in with the provider's key, not with a login.
            if (k != CliKind.ClaudeCompatible && st.LoggedIn == false) return CliState.NotLoggedIn;
            return CliState.Ready;
        }

        // MAIN THREAD. Starts a detection when nothing is known yet, or when the last one found a problem and is
        // older than RecheckSeconds (the player may have installed or logged in since). Cheap otherwise.
        public static void Touch(RimlingSettings s)
        {
            try
            {
                if (s == null || s.billingPath != BillingPath.Cli) return;
                var cli = RimlingServices.Cli;
                if (cli == null) return;
                var k = s.cliKind;
                lock (gate)
                {
                    if (busy.Contains(k)) return;
                    bool known = status.ContainsKey(k);
                    bool good = known && status[k].Found && status[k].LoggedIn != false;
                    if (known && (good || Now - (checkedAt.TryGetValue(k, out var at) ? at : 0f) < RecheckSeconds)) return;
                    busy.Add(k);
                }
                cli.DetectAsync(k, st =>
                {
                    if (st != null) Set(st);
                    else SetBusy(k, false);
                });
            }
            catch (Exception e) { SetBusy(s.cliKind, false); RLog.Debug("cli health: " + e.Message); }
        }
    }
}
