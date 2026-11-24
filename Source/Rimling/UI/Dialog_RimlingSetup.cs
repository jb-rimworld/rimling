using System;
using System.Collections.Generic;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // Setup assistant: Welcome -> How should Rimling think? -> Connect -> Voice -> Behaviour -> Personality & look
    // (ends with a "Thinking · Listening · Speaking" summary). Pet mode skips Connect and Behaviour.
    // Shown once automatically at the main menu, and from the settings ("Run setup assistant").
    public class Dialog_RimlingSetup : Window
    {
        enum Step { Welcome, Path, Connect, Voice, Behaviour, Personality }

        readonly List<Step> steps = new List<Step>();
        int index;
        readonly ScrollListing scroll = new ScrollListing();
        string hint;

        public override Vector2 InitialSize => new Vector2(Mathf.Min(880f, Verse.UI.screenWidth - 40f), Mathf.Min(720f, Verse.UI.screenHeight - 40f));

        public Dialog_RimlingSetup()
        {
            doCloseX = true;
            absorbInputAroundWindow = true;
            closeOnClickedOutside = false;
            closeOnAccept = false;
            closeOnCancel = true;
            forcePause = true;
            RebuildSteps();
        }

        static RimlingSettings S => RimlingMod.Settings;

        void RebuildSteps()
        {
            var cur = steps.Count > 0 ? steps[index] : Step.Welcome;
            steps.Clear();
            steps.Add(Step.Welcome);
            steps.Add(Step.Path);
            bool thinks = S != null && S.billingPath != BillingPath.None;
            if (thinks) steps.Add(Step.Connect);
            steps.Add(Step.Voice);
            if (thinks) steps.Add(Step.Behaviour);
            steps.Add(Step.Personality);
            index = Mathf.Max(0, steps.IndexOf(cur));
        }

        public override void PostOpen()
        {
            base.PostOpen();
            try { RimlingServices.Creature?.Emote("sparkle", 2.5f); } catch { }
        }

        public override void PreClose()
        {
            base.PreClose();
            SettingsApplier.Flush(true);
        }

        string StepTitle(Step st)
        {
            if (st == Step.Connect && S != null)
            {
                switch (S.billingPath)
                {
                    case BillingPath.Cli: return T("Rimling.UI.Setup.StepConnectCli");
                    case BillingPath.Custom: return T("Rimling.UI.Setup.StepConnectCustom");
                }
            }
            if (st == Step.Personality)
                return S != null && S.billingPath == BillingPath.None ? T("Rimling.UI.S2.Setup.StepLook") : T("Rimling.UI.S2.Setup.StepPersonality");
            if (st == Step.Voice && !MicSupported) return T("Rimling.UI.S2.Setup.StepVoiceNoMic");
            return T("Rimling.UI.Setup.Step" + st);
        }

        public override void DoWindowContents(Rect inRect)
        {
            var s = S;
            if (s == null) { Close(); return; }
            var step = steps[index];

            // ---- title + progress ----
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, inRect.width - 30f, 34f), StepTitle(step));
            Text.Font = GameFont.Tiny;
            GUI.color = Grey;
            Widgets.Label(new Rect(0f, 34f, inRect.width - 340f, 18f), T("Rimling.UI.Setup.StepOf", index + 1, steps.Count));
            GUI.color = Color.white;
            // "Do not ask again": the assistant stays reachable from the settings and the chat, it just stops opening by itself.
            bool dismissed = s.wizardDismissed;
            Widgets.CheckboxLabeled(new Rect(inRect.width - 340f, 30f, 336f, 22f), T("Rimling.Up.Wizard.DontAsk"), ref dismissed);
            if (dismissed != s.wizardDismissed) { s.wizardDismissed = dismissed; SettingsApplier.MarkSave(); }
            Text.Font = GameFont.Small;
            float segW = (inRect.width - (steps.Count - 1) * 4f) / steps.Count;
            for (int i = 0; i < steps.Count; i++)
                Widgets.DrawBoxSolid(new Rect(i * (segW + 4f), 54f, segW, 4f), i <= index ? Accent : new Color(1f, 1f, 1f, 0.15f));

            // ---- body ----
            float bottomH = 48f;
            var body = new Rect(0f, 66f, inRect.width, inRect.height - 66f - bottomH - 6f);
            var l = scroll.Begin(body);
            try
            {
                switch (step)
                {
                    case Step.Welcome: DrawWelcome(l, s); break;
                    case Step.Path: DrawPath(l, s); break;
                    case Step.Connect: DrawConnect(l, s); break;
                    case Step.Voice: DrawVoice(l, s); break;
                    case Step.Behaviour: DrawBehaviour(l, s); break;
                    case Step.Personality: DrawPersonality(l, s); break;
                }
            }
            catch (Exception e) { UiLog.Warn("setup step " + step, e); }
            finally { scroll.End(); }

            // ---- buttons ----
            float by = inRect.height - bottomH + 6f;
            const float bw = 170f;
            if (index == 0)
            {
                if (Widgets.ButtonText(new Rect(0f, by, bw, 40f), T("Rimling.UI.Setup.Later"))) Close();
                TooltipHandler.TipRegion(new Rect(0f, by, bw, 40f), T("Rimling.UI.Setup.LaterTip"));
            }
            else if (Widgets.ButtonText(new Rect(0f, by, bw, 40f), T("Rimling.UI.Setup.Back"))) Go(-1);

            string validation = Validate(step, s);
            if (!string.IsNullOrEmpty(validation))
            {
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleCenter;
                LabelColored(new Rect(bw + 10f, by, inRect.width - bw * 2f - 20f, 40f), validation, Warn);
                Text.Anchor = TextAnchor.UpperLeft;
                Text.Font = GameFont.Small;
            }
            else if (!string.IsNullOrEmpty(hint))
            {
                Text.Font = GameFont.Tiny;
                Text.Anchor = TextAnchor.MiddleCenter;
                LabelColored(new Rect(bw + 10f, by, inRect.width - bw * 2f - 20f, 40f), hint, Accent);
                Text.Anchor = TextAnchor.UpperLeft;
                Text.Font = GameFont.Small;
            }

            bool last = index == steps.Count - 1;
            if (Widgets.ButtonText(new Rect(inRect.width - bw, by, bw, 40f), last ? T("Rimling.UI.Setup.Finish") : T("Rimling.UI.Setup.Next")))
            {
                if (last) Finish(s);
                else { OnLeave(step, s); Go(1); }
            }
        }

        void Go(int delta)
        {
            RebuildSteps();
            index = Mathf.Clamp(index + delta, 0, steps.Count - 1);
            scroll.ScrollToTop();
            hint = null;
            SettingsApplier.Flush(true);
        }

        // Soft warnings: the player may continue anyway and fix things later in the settings.
        static string Validate(Step step, RimlingSettings s)
        {
            if (step != Step.Connect) return null;
            switch (s.billingPath)
            {
                case BillingPath.OpenRouter:
                    return string.IsNullOrEmpty(s.openRouterKey) ? T("Rimling.UI.Setup.WarnNoKey") : null;
                case BillingPath.Cli:
                    var st = CliSection.StatusOf(s.cliKind);
                    if (st != null && !st.Found) return T("Rimling.UI.Setup.WarnCliMissing", CliProgramName(s.cliKind));
                    // Claude Code with another provider signs in with that provider's key, not with a login.
                    if (s.cliKind == CliKind.ClaudeCompatible)
                    {
                        if (string.IsNullOrEmpty(CliCompatPresets.EffectiveBaseUrl(s))) return T("Rimling.UI.S2.Compat.NoAddress");
                        if (string.IsNullOrWhiteSpace(s.cliCompatKey)) return T("Rimling.UI.S2.Setup.WarnCompatKey", CompatPresetLabel(s.cliCompatPreset));
                        return null;
                    }
                    // Antigravity refuses to run without the player's OK (checkbox under its card).
                    if (s.cliKind == CliKind.Antigravity && !s.cliAgyConsent) return T("Rimling.UI.Setup.WarnAgyConsent");
                    if (st != null && st.LoggedIn == false) return T("Rimling.UI.Setup.WarnCliLogin", CliProgramName(s.cliKind));
                    return null;
                case BillingPath.Custom:
                    return string.IsNullOrEmpty(s.customTextBaseUrl) || string.IsNullOrEmpty(s.customTextModel) ? T("Rimling.UI.Custom.TextMissing") : null;
            }
            return null;
        }

        void OnLeave(Step step, RimlingSettings s)
        {
            if (step == Step.Connect && s.billingPath == BillingPath.OpenRouter && string.IsNullOrEmpty(s.orTextModel) && OpenRouterSection.HasSuggestions)
                OpenRouterSection.ApplySuggestions(s);
            if (step == Step.Path && s.billingPath == BillingPath.Cli) CliSection.DetectAll();
        }

        // ---------------- steps ----------------
        void DrawWelcome(Listing_Standard l, RimlingSettings s)
        {
            var tex = SkinUtil.Portrait(s);
            float picSize = 190f;
            var row = l.GetRect(picSize + 10f);
            if (tex != null) GUI.DrawTexture(new Rect(row.x + 10f, row.y + 5f, picSize, picSize), tex, ScaleMode.ScaleToFit);
            var tr = new Rect(row.x + picSize + 36f, row.y + 10f, row.width - picSize - 46f, row.height - 10f);
            Text.Font = GameFont.Medium;
            string hello = T("Rimling.UI.Setup.Hello");
            float hh = Text.CalcHeight(hello, tr.width);
            Widgets.Label(new Rect(tr.x, tr.y, tr.width, hh), hello);
            Text.Font = GameFont.Small;
            Widgets.Label(new Rect(tr.x, tr.y + hh + 8f, tr.width, tr.height - hh - 8f), T("Rimling.UI.Setup.WelcomeText"));
            l.Gap(10f);
            Note(l, T("Rimling.UI.Setup.WelcomeNote"));
        }

        void DrawPath(Listing_Standard l, RimlingSettings s)
        {
            l.Label(T("Rimling.UI.Setup.PathIntro"));
            l.Gap(6f);
            var paths = new[] { BillingPath.OpenRouter, BillingPath.Cli, BillingPath.Custom, BillingPath.None };
            float gap = 12f;
            float w = (l.ColumnWidth - gap) / 2f;
            for (int row = 0; row < 2; row++)
            {
                var a = paths[row * 2]; var b = paths[row * 2 + 1];
                float h = Mathf.Max(CardHeight(PathTitle(a), PathDesc(a), w), CardHeight(PathTitle(b), PathDesc(b), w)) + 8f;
                h = Mathf.Max(h, 120f);
                var rr = l.GetRect(h);
                PathCard(new Rect(rr.x, rr.y, w, h), a, s);
                PathCard(new Rect(rr.x + w + gap, rr.y, w, h), b, s);
                l.Gap(gap);
            }
            LocalAiCard.Draw(l, s);
        }

        static string PathTitle(BillingPath p) => T("Rimling.UI.Setup.Path" + p);
        static string PathDesc(BillingPath p) => p == BillingPath.OpenRouter && !MicSupported ? T("Rimling.Up.Setup.PathOpenRouter.DescNoMic") : T("Rimling.UI.Setup.Path" + p + ".Desc");

        void PathCard(Rect r, BillingPath p, RimlingSettings s)
        {
            if (Card(r, PathTitle(p), PathDesc(p), s.billingPath == p) && s.billingPath != p)
            {
                s.billingPath = p;
                SettingsApplier.MarkApi();
                SettingsApplier.MarkCli();
                RebuildSteps();
            }
        }

        void DrawConnect(Listing_Standard l, RimlingSettings s)
        {
            switch (s.billingPath)
            {
                case BillingPath.OpenRouter:
                    l.Label(T("Rimling.UI.Setup.OrIntro"));
                    l.Gap(6f);
                    OpenRouterSection.DrawKey(l, s);
                    l.GapLine(14f);
                    OpenRouterSection.DrawQuality(l, s);
                    l.Gap(8f);
                    OpenRouterSection.DrawModels(l, s);
                    if (!string.IsNullOrEmpty(s.openRouterKey) && string.IsNullOrEmpty(s.orTextModel) && !OpenRouterSection.HasSuggestions)
                        hint = T("Rimling.UI.Setup.HintFindModels");
                    else hint = null;
                    break;
                case BillingPath.Cli:
                    CliSection.Draw(l, s, true);
                    break;
                case BillingPath.Custom:
                    CustomSection.Draw(l, s, true);
                    break;
                default:
                    l.Label(T("Rimling.UI.Setup.PetText"));
                    break;
            }
        }

        void DrawVoice(Listing_Standard l, RimlingSettings s)
        {
            l.Label(MicSupported ? T("Rimling.UI.Setup.VoiceIntro") : T("Rimling.UI.S2.Setup.VoiceIntroNoMic"));
            if (s.billingPath == BillingPath.None)
            {
                // A pet without AI can still babble, but there is nobody to listen to the microphone.
                SubHeader(l, T("Rimling.UI.Voice.OutTitle"));
                foreach (VoiceOutput v in new[] { VoiceOutput.Off, VoiceOutput.Babble })
                {
                    if (l.RadioButton(VoiceOutputLabel(v), s.voiceOutput == v, 8f)) { s.voiceOutput = v; SettingsApplier.MarkSave(); }
                    Note(l, "      " + T("Rimling.UI.VoiceOut." + v + ".Desc"));
                }
                return;
            }
            VoiceSection.Draw(l, s, true);

            // Real voice output on Auto uses OpenRouter whenever a key is set (any billing path) and otherwise
            // falls back to the free computer voice (see VoiceEngines.ResolveTts), so it isn't blocked here. The
            // microphone has no such fallback: it needs either an OpenRouter key or a custom listening server,
            // and the subscription path offers neither by default. Let the player add the key right here instead
            // of sending them hunting through the settings after the wizard closes. (No microphone on a Mac.)
            if (MicSupported && s.billingPath == BillingPath.Cli && s.voiceInputEnabled
                && string.IsNullOrEmpty(s.openRouterKey) && string.IsNullOrEmpty(s.customSttBaseUrl))
            {
                l.GapLine(14f);
                l.Label(T("Rimling.UI.Setup.VoiceNeedsKey"));
                OpenRouterSection.DrawKey(l, s);
            }
        }

        // When Rimling speaks up, whether it asks first, what it may do, help offers (only with an AI connection).
        void DrawBehaviour(Listing_Standard l, RimlingSettings s)
        {
            BehaviourSection.DrawMode(l, s);
            l.GapLine(14f);
            BehaviourSection.DrawApproval(l, s, true);
            l.GapLine(14f);
            BehaviourSection.DrawPermissions(l, s);
            l.GapLine(14f);
            BehaviourSection.DrawOffers(l, s, true);
        }

        // Last page: personality (with an AI connection), look, and what Rimling will use.
        void DrawPersonality(Listing_Standard l, RimlingSettings s)
        {
            if (s.billingPath != BillingPath.None)
            {
                BehaviourSection.DrawPersonality(l, s);
                l.GapLine(14f);
            }
            CreatureSection.DrawSkins(l, s);
            l.GapLine(14f);
            EngineSummary.DrawBlock(l, s);
        }

        void Finish(RimlingSettings s)
        {
            s.firstRunDone = true;
            if (s.billingPath == BillingPath.None && s.voiceOutput == VoiceOutput.Speech) s.voiceOutput = VoiceOutput.Babble;
            SettingsApplier.MarkApi();
            SettingsApplier.MarkCli();
            SettingsApplier.Flush(true);
            Close();
            bool configured = s.HasChatBackendConfigured();
            try
            {
                var cr = RimlingServices.Creature;
                if (cr != null)
                {
                    cr.ReloadSkin();
                    cr.Visible = s.creatureVisible;
                    cr.React(CreatureMood.Love, 3f);
                    cr.Emote("heart", 3f);
                    cr.ShowBubble(configured ? T("Rimling.UI.Setup.Greeting", SkinUtil.CreatureName(s)) : T("Rimling.UI.Setup.GreetingPet", SkinUtil.CreatureName(s)));
                }
            }
            catch (Exception e) { UiLog.Warn("setup finish creature", e); }
            try { if (s.mcpEnabled && RimlingServices.Mcp != null && !RimlingServices.Mcp.Running) RimlingServices.Mcp.Start(); } catch (Exception e) { UiLog.Warn("setup mcp", e); }
            if (configured && RimlingServices.Brain != null) RimlingServices.Chat?.FocusInput();
        }
    }
}
