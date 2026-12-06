using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Rimling.Core;

namespace Rimling.Cli
{
    // ICliService: detection (installed? version? signed in?), sign-in via the CLI's own login flow,
    // and plain-language explanations incl. how usage is billed.
    public sealed class CliService : ICliService
    {
        readonly Dictionary<CliKind, CliStatus> last = new Dictionary<CliKind, CliStatus>();
        readonly HashSet<CliKind> loginRunning = new HashSet<CliKind>();
        readonly object gate = new object();

        // Most recent Detect() result (null if never run). Main or worker thread.
        public CliStatus LastStatus(CliKind kind)
        {
            lock (gate) return last.TryGetValue(kind, out var s) ? s : null;
        }

        public CliStatus Detect(CliKind kind)
        {
            var st = new CliStatus { Kind = kind };
            string name = CliKinds.DisplayName(kind);
            // The program to install/find (the compatible mode runs Claude Code).
            string prog = CliKinds.UsesClaudeBinary(kind) ? CliKinds.DisplayName(CliKind.ClaudeCode) : name;
            try
            {
                string exe = CliLocator.Find(kind, refresh: true);
                var ovState = CliLocator.OverrideState(kind, out _);
                bool badOverride = ovState == CliOverrideState.Missing;
                if (exe == null)
                {
                    st.Message = CliText.T("Rimling.Cli.Status.NotFound", prog);
                    if (badOverride) st.Message = CliText.T("Rimling.Cli.Status.OverrideMissing", prog) + " " + st.Message;
                    return Remember(st);
                }
                st.Found = true;
                st.Path = exe;

                var env = CliEnv.ForBinary(exe);
                string cwd = CliPaths.WorkDir(kind);
                var ver = CliProcess.Run(exe, new List<string> { "--version" }, cwd, env, 10000);
                st.Version = ParseVersion(ver.Stdout + "\n" + ver.Stderr);
                if (st.Version == null && (ver.TimedOut || ver.Error != null || (ver.ExitCode ?? 1) != 0))
                {
                    st.Message = CliText.T("Rimling.Cli.Status.NoAnswer", prog);
                    if (badOverride) st.Message = CliText.T("Rimling.Cli.Status.OverrideMissing", prog) + " " + st.Message;
                    return Remember(st);
                }

                string plan = null;
                switch (kind)
                {
                    case CliKind.ClaudeCode:
                    {
                        // `claude auth status` → JSON {loggedIn, subscriptionType, …}, rc 0 / 1 (§D).
                        var r = CliProcess.Run(exe, new List<string> { "auth", "status" }, cwd, env, 10000);
                        string outText = r.Stdout ?? "";
                        int brace = outText.IndexOf('{');
                        var j = brace >= 0 ? JsonValue.Parse(outText.Substring(brace)) : null;
                        if (j != null && j.IsObject && j.Has("loggedIn"))
                        {
                            st.LoggedIn = j.GetBool("loggedIn");
                            plan = j.GetString("subscriptionType");
                        }
                        else if (r.ExitCode == 0) st.LoggedIn = true;
                        else if (r.ExitCode == 1) st.LoggedIn = false;
                        break;
                    }
                    case CliKind.Codex:
                    {
                        // `codex login status` → "Logged in using ChatGPT" rc 0 / "Not logged in" rc 1 (§D).
                        var r = CliProcess.Run(exe, new List<string> { "login", "status" }, cwd, env, 10000);
                        string all = ((r.Stdout ?? "") + " " + (r.Stderr ?? "")).ToLowerInvariant();
                        if (all.Contains("not logged in")) st.LoggedIn = false;
                        else if (r.ExitCode == 0 && all.Contains("logged in")) st.LoggedIn = true;
                        else if (r.ExitCode == 1) st.LoggedIn = false;
                        if (st.LoggedIn == true && all.Contains("chatgpt")) plan = "ChatGPT";
                        break;
                    }
                    case CliKind.QwenCode:
                        // No status command since `qwen auth` was removed: read whether a provider is set up.
                        st.LoggedIn = QwenSetup.Configured(out _);
                        break;
                    case CliKind.ClaudeCompatible:
                        // Nothing to sign in to: the provider key and address come from Rimling's settings.
                        st.LoggedIn = CliCompat.Configured(RimlingMod.Settings, out _);
                        break;
                    default:
                        // agy: no side-effect-free status command is known (`agy models` may open a browser
                        // login when signed out), so only the token file is checked.
                        st.LoggedIn = AgyHome.UserSignedIn;
                        break;
                }

                string v = st.Version ?? "";
                if (kind == CliKind.ClaudeCompatible)
                {
                    var cs = RimlingMod.Settings;
                    string provider = CliCompat.ProviderName(cs);
                    if (st.LoggedIn == true) st.Message = CliText.T("Rimling.Cli.Status.CompatReady", CliKinds.DisplayName(CliKind.ClaudeCode), v, provider);
                    else { CliCompat.Configured(cs, out string why); st.Message = CliText.T("Rimling.Cli.Status.CompatFound", CliKinds.DisplayName(CliKind.ClaudeCode), v) + " " + why; }
                }
                else if (kind == CliKind.QwenCode && st.LoggedIn == false) st.Message = CliText.T("Rimling.Cli.Status.QwenNotSetUp", name, v);
                else if (kind == CliKind.QwenCode && st.LoggedIn == true) st.Message = CliText.T("Rimling.Cli.Status.QwenReady", name, v);
                else if (st.LoggedIn == false) st.Message = CliText.T("Rimling.Cli.Status.NotSignedIn", name);
                else if (kind == CliKind.Antigravity && !AgyHome.Consent) st.Message = CliText.T("Rimling.Cli.Status.AgyNeedsConsent", name, v);
                else if (st.LoggedIn == true)
                    st.Message = string.IsNullOrEmpty(plan) ? CliText.T("Rimling.Cli.Status.Ready", name, v) : CliText.T("Rimling.Cli.Status.ReadyPlan", name, v, PlanLabel(plan));
                else st.Message = CliText.T("Rimling.Cli.Status.SignInUnknown", name, v);
                // Found anyway: say that the entered path was ignored (never clear it silently).
                if (badOverride) st.Message = CliText.T("Rimling.Cli.Status.OverrideIgnored", prog) + " " + st.Message;
                else if (ovState == CliOverrideState.Stale) st.Message = CliText.T("Rimling.Cli.Status.OverrideStale", prog) + " " + st.Message;
                st.Message = st.Message.Replace("  ", " ").Replace(" .", ".");
            }
            catch (Exception e)
            {
                RLog.Exception("cli: detect " + kind, e);
                st.Message = CliText.T("Rimling.Cli.Status.NoAnswer", name);
            }
            return Remember(st);
        }

        CliStatus Remember(CliStatus st)
        {
            CliStatus prev;
            lock (gate)
            {
                last.TryGetValue(st.Kind, out prev);
                last[st.Kind] = st;
            }
            // Signed in/out or found/lost since the last check: ask the program for its models again.
            if (prev != null && (prev.LoggedIn != st.LoggedIn || prev.Path != st.Path)) CliModelCatalog.Forget(st.Kind);
            RLog.Debug("cli: detect " + st.Kind + ": found=" + st.Found + " version=" + st.Version + " loggedIn=" + st.LoggedIn);
            return st;
        }

        public void DetectAsync(CliKind kind, Action<CliStatus> onDone)
        {
            Task.Run(() =>
            {
                CliStatus st;
                try { st = Detect(kind); }
                catch (Exception e) { RLog.Exception("cli: detect", e); st = new CliStatus { Kind = kind, Message = e.Message }; }
                RimlingMainThread.Enqueue(() => { try { onDone?.Invoke(st); } catch (Exception e) { RLog.Exception("cli: detect callback", e); } });
            });
        }

        // Claude/Codex: runs `claude auth login` / `codex login` in the background; the CLI opens the browser
        // and receives the sign-in on its own localhost callback. Rimling never sees or types credentials.
        // agy has no login subcommand: a terminal window with agy opens and the player signs in there
        // (onDone(false, instructions) — the sign-in is not finished yet; "Search again" afterwards).
        // onDone's message is always a complete, translated sentence.
        public void StartLogin(CliKind kind, Action<bool, string> onDone)
        {
            string name = CliKinds.DisplayName(kind);
            lock (gate)
            {
                if (loginRunning.Contains(kind))
                {
                    Reply(onDone, false, CliText.T("Rimling.Cli.Login.Busy", name));
                    return;
                }
                loginRunning.Add(kind);
            }
            Task.Run(() =>
            {
                bool ok = false;
                string msg;
                try { ok = DoLogin(kind, name, out msg); }
                catch (Exception e)
                {
                    RLog.Exception("cli: login " + kind, e);
                    msg = CliText.T("Rimling.Cli.Login.Failed", name, CliKinds.LoginCommand(kind));
                }
                finally { lock (gate) loginRunning.Remove(kind); }
                Reply(onDone, ok, msg);
            });
        }

        bool DoLogin(CliKind kind, string name, out string msg)
        {
            if (kind == CliKind.ClaudeCompatible) return CompatLogin(out msg);
            string exe = CliLocator.Find(kind, refresh: true);
            if (exe == null) { msg = CliText.T("Rimling.Cli.Status.NotFound", name); return false; }

            // Already signed in: nothing to do.
            var before = Detect(kind);
            if (before.LoggedIn == true) { msg = CliText.T("Rimling.Cli.Login.Success", name); return true; }

            if (kind == CliKind.Antigravity || kind == CliKind.QwenCode)
            {
                // Not signed in yet (the player still has to do it in the window) → false + instructions.
                // Qwen Code: the provider is chosen with /auth inside qwen (`qwen auth` was removed).
                string okKey = kind == CliKind.QwenCode ? "Rimling.Cli.Login.QwenTerminal" : "Rimling.Cli.Login.Terminal";
                if (CliTerminal.Open(exe, new string[0], out string termErr)) { msg = CliText.T(okKey, name); return false; }
                RLog.Debug("cli: terminal failed: " + termErr);
                msg = CliText.T("Rimling.Cli.Login.TerminalFailed", name, CliKinds.LoginCommand(kind));
                return false;
            }

            var args = kind == CliKind.ClaudeCode ? new List<string> { "auth", "login" } : new List<string> { "login" };
            string url = null;
            bool wantsPaste = false;
            var urlRx = new Regex("https://[^\\s\"'<>]+");
            using (var cts = new System.Threading.CancellationTokenSource())
            {
                var r = CliProcess.Run(exe, args, CliPaths.WorkDir(kind), CliEnv.ForBinary(exe), 180000, keepStdinOpen: true, cancel: cts.Token,
                    onLine: line =>
                    {
                        if (url == null) { var m = urlRx.Match(line); if (m.Success) url = m.Value; }
                        // A prompt to paste a code needs a real terminal (Rimling never types into the CLI).
                        string low = line.ToLowerInvariant();
                        if (low.Contains("paste") && low.Contains("code")) { wantsPaste = true; try { cts.Cancel(); } catch (Exception) { } }
                    });
                var st = Detect(kind);
                if (st.LoggedIn == true) { msg = CliText.T("Rimling.Cli.Login.Success", name); return true; }

                string hint = url != null ? " " + CliText.T("Rimling.Cli.Login.VisitUrl", url) : "";
                if (r.TimedOut) { msg = CliText.T("Rimling.Cli.Login.TimedOut", name) + hint; return false; }
                // Needs a real terminal (code to paste, or ended quickly without success): let the player do it in one.
                if ((wantsPaste || r.Ms < 15000) && CliTerminal.Open(exe, args, out _)) { msg = CliText.T("Rimling.Cli.Login.Terminal", name); return false; }
                msg = CliText.T("Rimling.Cli.Login.Failed", name, CliKinds.LoginCommand(kind)) + hint;
                return false;
            }
        }

        // ClaudeCompatible has no sign-in: the player pastes the provider's key into Rimling's settings. "Log in"
        // opens the provider's key page in the browser (main thread) and says what to do.
        bool CompatLogin(out string msg)
        {
            var s = RimlingMod.Settings;
            string provider = CliCompat.ProviderName(s);
            if (CliLocator.Find(CliKind.ClaudeCompatible, refresh: true) == null)
            {
                msg = CliText.T("Rimling.Cli.Status.NotFound", CliKinds.DisplayName(CliKind.ClaudeCode));
                return false;
            }
            if (CliCompat.Configured(s, out string why))
            {
                msg = CliText.T("Rimling.Cli.Login.CompatReady", provider);
                return true;
            }
            string url = CliCompat.KeyPageUrl(s);
            if (CliCompat.Key(s).Length == 0 && !string.IsNullOrEmpty(url))
            {
                RimlingMainThread.Enqueue(() => { try { UnityEngine.Application.OpenURL(url); } catch (Exception e) { RLog.Exception("cli: open key page", e); } });
                msg = CliText.T("Rimling.Cli.Login.CompatKeyPage", provider, url);
                return false;
            }
            msg = why;
            return false;
        }

        static void Reply(Action<bool, string> onDone, bool ok, string msg)
        {
            if (onDone == null) return;
            RimlingMainThread.Enqueue(() => { try { onDone(ok, msg); } catch (Exception e) { RLog.Exception("cli: login callback", e); } });
        }

        public string Explain(CliKind kind)
        {
            switch (kind)
            {
                case CliKind.ClaudeCode: return CliText.T("Rimling.Cli.Explain.ClaudeCode");
                case CliKind.Codex: return CliText.T("Rimling.Cli.Explain.Codex");
                case CliKind.QwenCode: return CliText.T("Rimling.Cli.Explain.QwenCode");
                case CliKind.ClaudeCompatible: return CliText.T("Rimling.Cli.Explain.ClaudeCompatible", CliCompat.ProviderName(RimlingMod.Settings));
                default: return CliText.T("Rimling.Cli.Explain.Antigravity");
            }
        }

        // ---- round 2: models and effort levels per CLI (CliModelCatalog: asks the program, cached) ----
        public CliModelOptions ListModels(CliKind kind)
        {
            try { return CliModelCatalog.List(kind) ?? new CliModelOptions { Kind = kind }; }
            catch (Exception e)
            {
                RLog.Exception("cli: list models", e);
                return new CliModelOptions { Kind = kind };
            }
        }

        public void ListModelsAsync(CliKind kind, Action<CliModelOptions> onDone)
        {
            Task.Run(() =>
            {
                CliModelOptions o;
                try { o = ListModels(kind); }
                catch (Exception e) { RLog.Exception("cli: list models", e); o = new CliModelOptions { Kind = kind }; }
                RimlingMainThread.Enqueue(() => { try { onDone?.Invoke(o); } catch (Exception e) { RLog.Exception("cli: list models callback", e); } });
            });
        }

        static string ParseVersion(string text)
        {
            var m = Regex.Match(text ?? "", "(\\d+\\.\\d+\\.\\d+(?:[-+][0-9A-Za-z.\\-]+)?)");
            return m.Success ? m.Groups[1].Value : null;
        }

        static string PlanLabel(string plan)
        {
            if (string.IsNullOrEmpty(plan)) return plan;
            switch (plan.ToLowerInvariant())
            {
                case "max": return "Claude Max";
                case "pro": return "Claude Pro";
                case "team": return "Claude Team";
                case "enterprise": return "Claude Enterprise";
                default: return plan;
            }
        }
    }
}
