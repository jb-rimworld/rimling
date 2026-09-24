using System;
using System.Collections.Generic;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // "Use my existing AI subscription": finds Claude Code / Codex / Antigravity on this computer,
    // shows login state, lets the player pick one and log in. Shared by wizard step 3b and settings.
    public static class CliSection
    {
        static readonly CliKind[] Kinds = { CliKind.ClaudeCode, CliKind.Codex, CliKind.Antigravity };
        static readonly Dictionary<CliKind, CliStatus> status = new Dictionary<CliKind, CliStatus>();
        static readonly HashSet<CliKind> detecting = new HashSet<CliKind>();
        static readonly HashSet<CliKind> redetect = new HashSet<CliKind>();   // asked again while a search ran
        static readonly Dictionary<CliKind, string> loginMsg = new Dictionary<CliKind, string>();
        static readonly Dictionary<CliKind, bool> loginOk = new Dictionary<CliKind, bool>();
        static readonly HashSet<CliKind> loggingIn = new HashSet<CliKind>();
        static bool detectedOnce;
        static bool showOrKey;

        // Official install pages (checked 24.09.2026).
        static string InstallUrl(CliKind k)
        {
            switch (k)
            {
                case CliKind.Codex: return "https://github.com/openai/codex";
                case CliKind.Antigravity: return "https://antigravity.google/docs/getting-started?tab=cli";
                default: return "https://code.claude.com/docs/en/setup";
            }
        }

        public static void DetectAll()
        {
            var cli = RimlingServices.Cli;
            if (cli == null) return;
            detectedOnce = true;
            foreach (var k in Kinds) Detect(k);
        }

        static void Detect(CliKind k)
        {
            var cli = RimlingServices.Cli;
            if (cli == null) return;
            if (detecting.Contains(k)) { redetect.Add(k); return; }
            detecting.Add(k);
            try
            {
                cli.DetectAsync(k, st =>
                {
                    detecting.Remove(k);
                    if (st != null) status[k] = st;
                    if (redetect.Remove(k)) Detect(k);
                });
            }
            catch (Exception e) { detecting.Remove(k); redetect.Remove(k); UiLog.Warn("cli detect", e); }
        }

        public static bool AnyFound()
        {
            foreach (var kv in status) if (kv.Value != null && kv.Value.Found) return true;
            return false;
        }

        public static void Draw(Listing_Standard l, RimlingSettings s, bool wizard)
        {
            var cli = RimlingServices.Cli;
            if (cli == null)
            {
                Note(l, T("Rimling.UI.Cli.Unavailable"), Warn);
                return;
            }
            if (!detectedOnce) DetectAll();

            l.Label(T("Rimling.UI.Cli.Intro"));
            l.Gap(4f);
            foreach (var k in Kinds) DrawKind(l, s, cli, k);

            var r = l.GetRect(30f);
            bool busy = detecting.Count > 0;
            if (Button(r.LeftPart(0.4f), busy ? T("Rimling.UI.Cli.Searching") : T("Rimling.UI.Cli.Recheck"), !busy)) DetectAll();
            if (detectedOnce && !busy && !AnyFound()) Note(l, T("Rimling.UI.Cli.NoneFound"), Warn);

            if (!wizard)
            {
                SubHeader(l, T("Rimling.UI.Cli.AdvancedTitle"));
                if (TrimmedTextRow(l, "cli.path", T("Rimling.UI.Cli.PathOverride"), ref s.cliPathOverride)) SettingsApplier.MarkCli();
                Note(l, T("Rimling.UI.Cli.PathOverrideNote"));
                if (TrimmedTextRow(l, "cli.model", T("Rimling.UI.Cli.Model"), ref s.cliModel)) SettingsApplier.MarkCli();
                Note(l, T("Rimling.UI.Cli.ModelNote"));
            }
            else if (detectedOnce && !busy)
            {
                // The wizard hides the path field: tell the player where it is if Rimling can't find the program.
                var sel = StatusOf(s.cliKind);
                if (!AnyFound() || (s.billingPath == BillingPath.Cli && sel != null && !sel.Found))
                    Note(l, T("Rimling.UI.Cli.PathInSettings"));
            }

            SubHeader(l, T("Rimling.UI.Cli.VoiceTitle"));
            Note(l, T("Rimling.UI.Cli.VoiceNote"));
            string nk = SecretRow(l, T("Rimling.UI.OR.Key"), s.openRouterKey, ref showOrKey, 0.22f);
            if (nk != (s.openRouterKey ?? "")) { s.openRouterKey = nk; SettingsApplier.MarkApi(); }
            if (Widgets.ButtonText(l.GetRect(26f).LeftPart(0.5f), T("Rimling.UI.OR.GetKeyPage"), false)) OpenUrl(OpenRouterSection.KeysUrl);
        }

        static void DrawKind(Listing_Standard l, RimlingSettings s, ICliService cli, CliKind k)
        {
            status.TryGetValue(k, out var st);
            bool selected = s.billingPath == BillingPath.Cli && s.cliKind == k;
            string explain = "";
            try { explain = cli.Explain(k) ?? ""; } catch (Exception e) { UiLog.Warn("cli explain", e); }

            string stateText; Color stateColor;
            if (detecting.Contains(k)) { stateText = T("Rimling.UI.Cli.Searching"); stateColor = Grey; }
            else if (st == null) { stateText = T("Rimling.UI.Cli.Unknown"); stateColor = Grey; }
            else if (!st.Found) { stateText = T("Rimling.UI.Cli.NotFound"); stateColor = Bad; }
            else if (st.LoggedIn == true) { stateText = T("Rimling.UI.Cli.Ready"); stateColor = Good; }
            else if (st.LoggedIn == false) { stateText = T("Rimling.UI.Cli.NeedsLogin"); stateColor = Warn; }
            else { stateText = T("Rimling.UI.Cli.FoundUnknownLogin"); stateColor = Warn; }

            string title = CliProgramName(k);
            string desc = explain;
            if (st != null && !string.IsNullOrEmpty(st.Message)) desc = st.Message + (desc.Length > 0 ? "\n" + desc : "");
            float w = l.ColumnWidth;
            float h = Mathf.Max(CardHeight(title, desc, w - 170f) + 22f, 96f);
            var r = l.GetRect(h);
            Widgets.DrawOptionBackground(r, selected);
            var inner = r.ContractedBy(10f);
            var radio = new Rect(inner.x, inner.y, 24f, 24f);
            bool radioClicked = Widgets.RadioButton(radio.position, selected);
            var textRect = new Rect(inner.x + 30f, inner.y, inner.width - 30f - 140f, inner.height);
            Widgets.Label(new Rect(textRect.x, textRect.y, textRect.width, 24f), title);
            LabelColored(new Rect(textRect.x, textRect.y + 22f, textRect.width, 22f), stateText, stateColor);
            Text.Font = GameFont.Tiny;
            GUI.color = Grey;
            Widgets.Label(new Rect(textRect.x, textRect.y + 44f, textRect.width, textRect.height - 44f), desc);
            GUI.color = Color.white;
            Text.Font = GameFont.Small;

            var btn = new Rect(inner.xMax - 132f, inner.y, 132f, 30f);
            bool clickedButton = false;
            bool notFound = st != null && !st.Found && !detecting.Contains(k);
            if (notFound)
            {
                // Typical app subscribers don't have the command-line program yet: point to the official page.
                if (Button(btn, T("Rimling.UI.Cli.Install"), true, T("Rimling.UI.Cli.InstallTip")))
                {
                    clickedButton = true;
                    OpenUrl(InstallUrl(k));
                }
            }
            else if (st != null && st.Found && st.LoggedIn != true)
            {
                bool busy = loggingIn.Contains(k);
                string tip = k == CliKind.Antigravity ? T("Rimling.UI.Cli.LoginTipAgy") : T("Rimling.UI.Cli.LoginTip");
                if (Button(btn, busy ? T("Rimling.UI.Cli.LoggingIn") : T("Rimling.UI.Cli.Login"), !busy, tip))
                {
                    clickedButton = true;
                    StartLogin(cli, k);
                }
            }
            if (radioClicked || (!clickedButton && !Mouse.IsOver(btn) && Widgets.ButtonInvisible(r)))
            {
                if (!selected)
                {
                    s.cliKind = k;
                    s.billingPath = BillingPath.Cli;
                    SettingsApplier.MarkCli();
                }
            }

            // Below the card, full width: sign-in feedback, install help and the Antigravity consent.
            if (loginMsg.TryGetValue(k, out var lm) && !string.IsNullOrEmpty(lm))
                Note(l, lm, loginOk.TryGetValue(k, out var lok) && lok ? Good : Accent);
            if (notFound) Note(l, T("Rimling.UI.Cli.InstallHint." + k));
            if (k == CliKind.Antigravity && (selected || s.cliAgyConsent)) DrawAgyConsent(l, s);
            l.Gap(6f);
        }

        // Antigravity only runs after the player agreed to the private helper folder that links to their Google
        // login (explained in the card above). Taking the OK back removes the link again (Cli module).
        static void DrawAgyConsent(Listing_Standard l, RimlingSettings s)
        {
            bool c = s.cliAgyConsent;
            l.CheckboxLabeled(T("Rimling.UI.Cli.AgyConsent"), ref c, T("Rimling.UI.Cli.AgyConsentTip"));
            if (c != s.cliAgyConsent)
            {
                s.cliAgyConsent = c;
                SettingsApplier.MarkCli();
                SettingsApplier.Flush(true);
                Detect(CliKind.Antigravity);   // the status line depends on the OK
            }
            Note(l, c ? T("Rimling.UI.Cli.AgyConsentOn") : T("Rimling.UI.Cli.AgyConsentOff"), c ? Grey : Warn);
        }

        static void StartLogin(ICliService cli, CliKind k)
        {
            loggingIn.Add(k);
            loginOk[k] = false;
            // Antigravity signs in inside a terminal window, the others in the browser.
            loginMsg[k] = k == CliKind.Antigravity ? T("Rimling.UI.Cli.LoginTerminal") : T("Rimling.UI.Cli.LoginBrowser");
            try
            {
                cli.StartLogin(k, (ok, msg) =>
                {
                    loggingIn.Remove(k);
                    loginOk[k] = ok;
                    // The service's message is already a complete sentence (it may also be instructions, e.g.
                    // "sign in in the terminal window"), so it is shown as it is.
                    loginMsg[k] = !string.IsNullOrEmpty(msg) ? msg : ok ? T("Rimling.UI.Cli.LoginOk") : T("Rimling.UI.Cli.LoginFailed", "?");
                    Detect(k);
                });
            }
            catch (Exception e) { loggingIn.Remove(k); loginOk[k] = false; loginMsg[k] = T("Rimling.UI.Cli.LoginFailed", e.Message); UiLog.Warn("cli login", e); }
        }

        public static CliStatus StatusOf(CliKind k) => status.TryGetValue(k, out var st) ? st : null;
    }
}
