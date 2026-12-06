using System;
using System.Collections.Generic;
using Rimling.Cli;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // "Use my existing AI subscription": finds Claude Code / Codex / Antigravity / Qwen Code on this computer (and
    // Claude Code pointed at another provider), shows login state, lets the player pick one, log in, and choose the
    // model and effort. Shared by wizard step 3b and settings.
    public static class CliSection
    {
        static readonly CliKind[] Kinds = { CliKind.ClaudeCode, CliKind.Codex, CliKind.Antigravity, CliKind.QwenCode, CliKind.ClaudeCompatible };
        static readonly Dictionary<CliKind, CliStatus> status = new Dictionary<CliKind, CliStatus>();
        static readonly HashSet<CliKind> detecting = new HashSet<CliKind>();
        static readonly HashSet<CliKind> redetect = new HashSet<CliKind>();   // asked again while a search ran
        static readonly Dictionary<CliKind, string> loginMsg = new Dictionary<CliKind, string>();
        static readonly Dictionary<CliKind, bool> loginOk = new Dictionary<CliKind, bool>();
        static readonly HashSet<CliKind> loggingIn = new HashSet<CliKind>();
        static bool detectedOnce;
        static bool showOrKey;
        static bool showCompatKey;
        // Models / effort levels per program (ICliService.ListModelsAsync), asked once per program and on "Refresh".
        static readonly Dictionary<CliKind, CliModelOptions> modelOptions = new Dictionary<CliKind, CliModelOptions>();
        static readonly HashSet<CliKind> modelsLoading = new HashSet<CliKind>();
        static readonly HashSet<CliKind> modelsReload = new HashSet<CliKind>();

        // Official install pages (checked 24.09.2026).
        static string InstallUrl(CliKind k)
        {
            switch (k)
            {
                case CliKind.Codex: return "https://github.com/openai/codex";
                case CliKind.Antigravity: return "https://antigravity.google/docs/getting-started?tab=cli";
                case CliKind.QwenCode: return "https://github.com/QwenLM/qwen-code";
                default: return "https://code.claude.com/docs/en/setup";   // Claude Code, also for other providers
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
            CliHealth.SetBusy(k, true);
            try
            {
                cli.DetectAsync(k, st =>
                {
                    detecting.Remove(k);
                    CliHealth.SetBusy(k, false);
                    if (st != null) { status[k] = st; CliHealth.Set(st); }
                    if (redetect.Remove(k)) Detect(k);
                });
            }
            catch (Exception e) { detecting.Remove(k); redetect.Remove(k); CliHealth.SetBusy(k, false); UiLog.Warn("cli detect", e); }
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
            ConnectionTest.DrawRow(l, s, BillingPath.Cli);

            // Model and effort of the chosen program (the wizard only shows it once a program is picked).
            if (!wizard || s.billingPath == BillingPath.Cli)
            {
                l.GapLine(12f);
                if (s.cliKind == CliKind.ClaudeCompatible) DrawCompat(l, s);
                DrawModelChoice(l, s, cli, s.cliKind);
            }

            if (!wizard)
            {
                SubHeader(l, T("Rimling.UI.Cli.AdvancedTitle"));
                if (TrimmedTextRow(l, "cli.path", T("Rimling.UI.Cli.PathOverride"), ref s.cliPathOverride)) SettingsApplier.MarkCli();
                Note(l, T("Rimling.UI.Cli.PathOverrideNote"));
                DrawOverrideWarning(l, s);
            }
            else if (detectedOnce && !busy)
            {
                DrawOverrideWarning(l, s);
                // The wizard hides the path field: tell the player where it is if Rimling can't find the program.
                var sel = StatusOf(s.cliKind);
                if (!AnyFound() || (s.billingPath == BillingPath.Cli && sel != null && !sel.Found))
                    Note(l, T("Rimling.UI.Cli.PathInSettings"));
            }

            SubHeader(l, T("Rimling.UI.Cli.VoiceTitle"));
            Note(l, MicSupported ? T("Rimling.UI.Cli.VoiceNote") : T("Rimling.UI.S2.Cli.VoiceNoteNoMic"));
            string nk = SecretRow(l, T("Rimling.UI.OR.Key"), s.openRouterKey, ref showOrKey, 0.22f);
            if (nk != (s.openRouterKey ?? "")) { s.openRouterKey = nk; SettingsApplier.MarkApi(); }
            if (Widgets.ButtonText(l.GetRect(26f).LeftPart(0.5f), T("Rimling.UI.OR.GetKeyPage"), false)) OpenUrl(OpenRouterSection.KeysUrl);
        }

        // A "Program path" that points nowhere (or at an older Store install): say so, name what Rimling does
        // instead, and offer to clear the field. Never clears it by itself.
        static void DrawOverrideWarning(Listing_Standard l, RimlingSettings s)
        {
            var state = CliLocator.OverrideState(s.cliKind, out _);
            if (state != CliOverrideState.Missing && state != CliOverrideState.Stale) return;
            string prog = CliKinds.UsesClaudeBinary(s.cliKind) ? CliKinds.DisplayName(CliKind.ClaudeCode) : CliKinds.DisplayName(s.cliKind);
            string text;
            if (state == CliOverrideState.Stale) text = T("Rimling.Cli.Status.OverrideStale", prog);
            else
            {
                var st = StatusOf(s.cliKind);
                text = st != null && st.Found ? T("Rimling.Cli.Status.OverrideIgnored", prog) : T("Rimling.Cli.Status.OverrideMissing", prog);
            }
            Note(l, text, Warn);
            if (Button(l.GetRect(26f).LeftPart(0.4f), T("Rimling.UI.Cli.ClearPath")))
            {
                s.cliPathOverride = "";
                SettingsApplier.MarkCli();
            }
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
            else if (k == CliKind.ClaudeCompatible)
            {
                // Signs in with the provider's key (below), not with a login.
                if (HasCompatSetup(s)) { stateText = T("Rimling.UI.Cli.Ready"); stateColor = Good; }
                else { stateText = T("Rimling.UI.S2.Cli.NeedsKey"); stateColor = Warn; }
            }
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
            else if (st != null && st.Found && st.LoggedIn != true && k != CliKind.ClaudeCompatible)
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
            if (notFound) Note(l, InstallHint(k));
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

        static string InstallHint(CliKind k)
        {
            switch (k)
            {
                case CliKind.QwenCode:
                case CliKind.ClaudeCompatible:
                    return T("Rimling.UI.S2.Cli.InstallHint." + k);
                default:
                    return T("Rimling.UI.Cli.InstallHint." + k);
            }
        }

        // ---------------- Claude Code with another provider ----------------
        // True when a key and an address are there (the program itself is checked by the search).
        public static bool HasCompatSetup(RimlingSettings s) =>
            s != null && !string.IsNullOrWhiteSpace(s.cliCompatKey) && !string.IsNullOrEmpty(CliCompatPresets.EffectiveBaseUrl(s));

        static void DrawCompat(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.UI.S2.Compat.Title"));
            Note(l, T("Rimling.UI.S2.Compat.Intro"));

            // provider
            var preset = CliCompatPresets.Find(s.cliCompatPreset);
            var r = l.GetRect(28f);
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(r.LeftPart(0.22f), T("Rimling.UI.S2.Compat.Provider"));
            Text.Anchor = TextAnchor.UpperLeft;
            if (Widgets.ButtonText(new Rect(r.x + r.width * 0.22f, r.y, r.width * 0.39f, r.height), CompatPresetLabel(s.cliCompatPreset)))
            {
                var opts = new List<FloatMenuOption>();
                foreach (var p in CliCompatPresets.All)
                {
                    if (p == null || string.IsNullOrEmpty(p.Id)) continue;
                    string id = p.Id;
                    opts.Add(new FloatMenuOption((id == s.cliCompatPreset ? "> " : "") + CompatPresetLabel(id), () => SelectPreset(s, id)));
                }
                Find.WindowStack.Add(new FloatMenu(opts));
            }
            l.Gap(2f);

            // address: typed by the player only for "custom"; the presets bring their own
            bool custom = preset == null || preset.Id == CliCompatPresets.Custom || string.IsNullOrEmpty(preset.BaseUrl);
            if (custom)
            {
                if (TrimmedTextRow(l, "cli.compat.url", T("Rimling.UI.S2.Compat.Address"), ref s.cliCompatBaseUrl, 0.22f)) SettingsApplier.MarkCli();
                Note(l, "      " + T("Rimling.UI.S2.Compat.AddressNote"));
            }
            else
            {
                var ar = l.GetRect(24f);
                Text.Anchor = TextAnchor.MiddleLeft;
                Widgets.Label(ar.LeftPart(0.22f), T("Rimling.UI.S2.Compat.Address"));
                LabelColored(new Rect(ar.x + ar.width * 0.22f, ar.y, ar.width * 0.78f, ar.height), preset.BaseUrl, Grey);
                Text.Anchor = TextAnchor.UpperLeft;
                l.Gap(2f);
            }

            // key (secret: masked, never logged, handed to Claude Code through its environment by the Cli module)
            string nk = SecretRow(l, T("Rimling.UI.S2.Compat.Key"), s.cliCompatKey, ref showCompatKey, 0.22f);
            if (nk != (s.cliCompatKey ?? "")) { s.cliCompatKey = nk; SettingsApplier.MarkCli(); }
            if (preset != null && !string.IsNullOrEmpty(preset.KeyPageUrl))
            {
                if (Widgets.ButtonText(l.GetRect(26f).LeftPart(0.5f), T("Rimling.UI.S2.Compat.GetKey", CompatPresetLabel(preset.Id)), false))
                    OpenUrl(preset.KeyPageUrl);
            }
            Note(l, T("Rimling.UI.S2.Compat.KeyNote"));
            bool metered = s.cliCompatMetered;
            l.CheckboxLabeled(T("Rimling.UI.S2.Compat.Metered"), ref metered, T("Rimling.UI.S2.Compat.MeteredTip"));
            if (metered != s.cliCompatMetered) s.cliCompatMetered = metered;
            if (string.IsNullOrEmpty(CliCompatPresets.EffectiveBaseUrl(s))) Note(l, T("Rimling.UI.S2.Compat.NoAddress"), Warn);
            else if (string.IsNullOrWhiteSpace(s.cliCompatKey)) Note(l, T("Rimling.UI.S2.Compat.NoKey", CompatPresetLabel(s.cliCompatPreset)), Warn);
        }

        // Picking a provider pre-fills its address (kept for "custom" as a starting point) and its model.
        static void SelectPreset(RimlingSettings s, string id)
        {
            if (s.cliCompatPreset == id) return;
            var p = CliCompatPresets.Find(id);
            s.cliCompatPreset = id;
            if (p != null && p.Id != CliCompatPresets.Custom && !string.IsNullOrEmpty(p.BaseUrl)) s.cliCompatBaseUrl = p.BaseUrl;
            // A model of the old provider would not exist at the new one.
            s.SetCliModel(CliKind.ClaudeCompatible, p?.DefaultModel ?? "");
            SettingsApplier.MarkCli();
            LoadModels(CliKind.ClaudeCompatible, true);
        }

        // ---------------- model + effort ----------------
        static void LoadModels(CliKind k, bool force)
        {
            var cli = RimlingServices.Cli;
            if (cli == null) return;
            if (modelsLoading.Contains(k)) { if (force) modelsReload.Add(k); return; }
            if (!force && modelOptions.ContainsKey(k)) return;
            modelsLoading.Add(k);
            try
            {
                cli.ListModelsAsync(k, o =>
                {
                    modelsLoading.Remove(k);
                    modelOptions[k] = o ?? new CliModelOptions { Kind = k };
                    if (modelsReload.Remove(k)) LoadModels(k, true);
                });
            }
            catch (Exception e)
            {
                modelsLoading.Remove(k); modelsReload.Remove(k);
                modelOptions[k] = new CliModelOptions { Kind = k };   // don't ask again every frame
                UiLog.Warn("cli models", e);
            }
        }

        static void DrawModelChoice(Listing_Standard l, RimlingSettings s, ICliService cli, CliKind k)
        {
            SubHeader(l, T("Rimling.UI.S2.Cli.ModelTitle", CliProgramName(k)));
            LoadModels(k, false);
            modelOptions.TryGetValue(k, out var o);
            bool loading = modelsLoading.Contains(k);

            // model
            string model = s.CliModelFor(k);
            string defModel = o != null ? o.DefaultModel : null;
            ChoiceRow(l, "cli.model." + k, T("Rimling.UI.S2.Cli.Model"), model,
                string.IsNullOrEmpty(model) ? DefaultLabel(defModel, false) : SafeText(model),
                () =>
                {
                    var opts = new List<FloatMenuOption>();
                    string cur = s.CliModelFor(k);
                    opts.Add(new FloatMenuOption((cur.Length == 0 ? "> " : "") + DefaultLabel(defModel, false), () => SetModel(s, k, "")));
                    if (o != null)
                        foreach (var m in o.Models)
                        {
                            if (string.IsNullOrEmpty(m)) continue;
                            string mm = m;
                            opts.Add(new FloatMenuOption((mm == cur ? "> " : "") + SafeText(mm), () => SetModel(s, k, mm)));
                        }
                    return opts;
                },
                v => SetModel(s, k, v), T("Rimling.UI.S2.Cli.ModelTip"));

            // effort (not every program has one)
            string effort = s.CliEffortFor(k);
            bool hasEffort = k != CliKind.QwenCode && ((o != null && o.Efforts.Count > 0) || effort.Length > 0);
            if (hasEffort)
            {
                string defEffort = o != null ? o.DefaultEffort : null;
                ChoiceRow(l, "cli.effort." + k, T("Rimling.UI.S2.Cli.Effort"), effort,
                    string.IsNullOrEmpty(effort) ? DefaultLabel(defEffort, true) : EffortLabel(effort),
                    () =>
                    {
                        var opts = new List<FloatMenuOption>();
                        string cur = s.CliEffortFor(k);
                        opts.Add(new FloatMenuOption((cur.Length == 0 ? "> " : "") + DefaultLabel(defEffort, true), () => SetEffort(s, k, "")));
                        if (o != null)
                            foreach (var e in o.Efforts)
                            {
                                if (string.IsNullOrEmpty(e)) continue;
                                string ee = e;
                                opts.Add(new FloatMenuOption((ee == cur ? "> " : "") + EffortLabel(ee), () => SetEffort(s, k, ee)));
                            }
                        return opts;
                    },
                    v => SetEffort(s, k, v), T("Rimling.UI.S2.Cli.EffortTip"));
            }
            else if (!loading && o != null) Note(l, "      " + T("Rimling.UI.S2.Cli.NoEffort"));

            // refresh + where the list comes from
            var r = l.GetRect(28f);
            if (Button(r.LeftPart(0.4f), loading ? T("Rimling.UI.S2.Cli.Loading", CliProgramName(k)) : T("Rimling.UI.S2.Cli.Refresh"), !loading && cli != null))
            {
                SettingsApplier.Flush(true);
                LoadModels(k, true);
            }
            l.Gap(2f);
            if (o != null && !loading)
            {
                Note(l, o.Live ? T("Rimling.UI.S2.Cli.ListLive") : T("Rimling.UI.S2.Cli.ListBuiltIn"));
                if (!string.IsNullOrEmpty(o.Note)) Note(l, o.Note);
            }
        }

        static string DefaultLabel(string def, bool effort)
        {
            if (string.IsNullOrEmpty(def)) return T("Rimling.UI.S2.Cli.Default");
            return T("Rimling.UI.S2.Cli.DefaultNamed", effort ? EffortLabel(def) : SafeText(def));
        }

        static void SetModel(RimlingSettings s, CliKind k, string v)
        {
            v = (v ?? "").Trim();
            if (v == s.CliModelFor(k)) return;
            s.SetCliModel(k, v);
            SettingsApplier.MarkCli();
        }

        static void SetEffort(RimlingSettings s, CliKind k, string v)
        {
            v = (v ?? "").Trim();
            if (v == s.CliEffortFor(k)) return;
            s.SetCliEffort(k, v);
            // Effort is a per-turn preference, not a request to discard the native conversation.
            SettingsApplier.MarkSave();
        }

        // caption | dropdown with the known choices | free text (any name the program understands)
        static void ChoiceRow(Listing_Standard l, string fieldId, string caption, string value, string buttonLabel,
            Func<List<FloatMenuOption>> menu, Action<string> set, string tip)
        {
            var r = l.GetRect(28f);
            float capW = r.width * 0.22f;
            float btnW = (r.width - capW) * 0.5f - 4f;
            var capR = new Rect(r.x, r.y, capW, r.height);
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(capR, caption);
            Text.Anchor = TextAnchor.UpperLeft;
            if (!string.IsNullOrEmpty(tip)) TooltipHandler.TipRegion(capR, tip);
            var btnR = new Rect(capR.xMax, r.y, btnW, r.height);
            if (Widgets.ButtonText(btnR, (buttonLabel ?? "").Truncate(btnW - 16f)))
            {
                List<FloatMenuOption> opts = null;
                try { opts = menu(); } catch (Exception e) { UiLog.Warn("cli choice menu", e); }
                if (opts != null && opts.Count > 0)
                {
                    // A focused text field next to the button keeps its own edit buffer and would write the OLD value back
                    // on the next frame (the choice seemed not to stick): drop the focus and the buffer when a choice is made.
                    foreach (var opt in opts)
                    {
                        var act = opt.action;
                        if (act == null) continue;
                        opt.action = () => { try { GUI.FocusControl(null); GUIUtility.keyboardControl = 0; } catch { } ForgetFieldBuffer(fieldId); act(); };
                    }
                    GUI.FocusControl(null);
                    Find.WindowStack.Add(new FloatMenu(opts));
                }
            }
            var fR = new Rect(btnR.xMax + 8f, r.y, r.xMax - btnR.xMax - 8f, r.height);
            string v = value ?? "";
            if (TrimmedTextField(fR, fieldId, ref v)) set(v);
            TooltipHandler.TipRegion(fR, T("Rimling.UI.S2.Cli.TypeTip"));
            l.Gap(2f);
        }
    }
}
