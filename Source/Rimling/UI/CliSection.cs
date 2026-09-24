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
        static readonly Dictionary<CliKind, string> loginMsg = new Dictionary<CliKind, string>();
        static readonly HashSet<CliKind> loggingIn = new HashSet<CliKind>();
        static bool detectedOnce;
        static bool showOrKey;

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
            if (cli == null || detecting.Contains(k)) return;
            detecting.Add(k);
            try
            {
                cli.DetectAsync(k, st =>
                {
                    detecting.Remove(k);
                    if (st != null) status[k] = st;
                });
            }
            catch (Exception e) { detecting.Remove(k); UiLog.Warn("cli detect", e); }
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
                string p = TextRow(l, T("Rimling.UI.Cli.PathOverride"), s.cliPathOverride);
                if (p != (s.cliPathOverride ?? "")) { s.cliPathOverride = p.Trim(); SettingsApplier.MarkCli(); }
                Note(l, T("Rimling.UI.Cli.PathOverrideNote"));
                string m = TextRow(l, T("Rimling.UI.Cli.Model"), s.cliModel);
                if (m != (s.cliModel ?? "")) { s.cliModel = m.Trim(); SettingsApplier.MarkCli(); }
                Note(l, T("Rimling.UI.Cli.ModelNote"));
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
            if (st != null && st.Found && st.LoggedIn != true)
            {
                bool busy = loggingIn.Contains(k);
                if (Button(btn, busy ? T("Rimling.UI.Cli.LoggingIn") : T("Rimling.UI.Cli.Login"), !busy, T("Rimling.UI.Cli.LoginTip")))
                {
                    clickedButton = true;
                    StartLogin(cli, k);
                }
            }
            if (loginMsg.TryGetValue(k, out var lm) && !string.IsNullOrEmpty(lm))
            {
                Text.Font = GameFont.Tiny;
                LabelColored(new Rect(btn.x - 10f, btn.yMax + 2f, btn.width + 10f, inner.height - 32f), lm, Accent);
                Text.Font = GameFont.Small;
            }
            if (radioClicked || (!clickedButton && !Mouse.IsOver(btn) && Widgets.ButtonInvisible(r)))
            {
                s.cliKind = k;
                s.billingPath = BillingPath.Cli;
                SettingsApplier.MarkCli();
            }
            l.Gap(6f);
        }

        static void StartLogin(ICliService cli, CliKind k)
        {
            loggingIn.Add(k);
            loginMsg[k] = T("Rimling.UI.Cli.LoginBrowser");
            try
            {
                cli.StartLogin(k, (ok, msg) =>
                {
                    loggingIn.Remove(k);
                    loginMsg[k] = ok ? T("Rimling.UI.Cli.LoginOk") : T("Rimling.UI.Cli.LoginFailed", msg ?? "?");
                    Detect(k);
                });
            }
            catch (Exception e) { loggingIn.Remove(k); loginMsg[k] = T("Rimling.UI.Cli.LoginFailed", e.Message); UiLog.Warn("cli login", e); }
        }

        public static CliStatus StatusOf(CliKind k) => status.TryGetValue(k, out var st) ? st : null;
    }
}
