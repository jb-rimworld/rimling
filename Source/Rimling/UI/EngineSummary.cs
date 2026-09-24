using System;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // "Thinking: … · Listening: … · Speaking: …" – what Rimling really uses right now, in plain words.
    // Shown above every settings tab and at the end of the setup assistant. MAIN THREAD (reads the voice service).
    public static class EngineSummary
    {
        public static string Line(RimlingSettings s)
        {
            if (s == null) return "";
            return T("Rimling.UI.S2.Sum.Line", Thinking(s), Listening(s), Speaking(s));
        }

        // ---- thinking ----
        public static string Thinking(RimlingSettings s)
        {
            switch (s.billingPath)
            {
                case BillingPath.OpenRouter:
                    if (!s.HasOpenRouterKey) return T("Rimling.UI.S2.Sum.ThinkOrNoKey");
                    return T("Rimling.UI.S2.Sum.ThinkOr", string.IsNullOrEmpty(s.orTextModel) ? T("Rimling.UI.S2.Sum.AutoModel") : ShortModel(s.orTextModel));
                case BillingPath.Cli:
                    return CliThinking(s);
                case BillingPath.Custom:
                    if (string.IsNullOrEmpty(s.customTextBaseUrl) || string.IsNullOrEmpty(s.customTextModel)) return T("Rimling.UI.S2.Sum.ThinkCustomMissing");
                    return T("Rimling.UI.S2.Sum.ThinkCustom", ShortModel(s.customTextModel));
                default:
                    return T("Rimling.UI.S2.Sum.ThinkNone");
            }
        }

        static string CliThinking(RimlingSettings s)
        {
            var k = s.cliKind;
            string model = s.CliModelFor(k);
            string effort = s.CliEffortFor(k);
            string detail = string.IsNullOrEmpty(model) ? T("Rimling.UI.S2.Sum.CliDefaultModel") : ShortModel(model);
            if (!string.IsNullOrEmpty(effort)) detail = T("Rimling.UI.S2.Sum.CliEffort", detail, EffortLabel(effort));
            string who = k == CliKind.ClaudeCompatible
                ? T("Rimling.UI.S2.Sum.ThinkCompat", CompatPresetLabel(s.cliCompatPreset))
                : CliProgramName(k);
            return T("Rimling.UI.S2.Sum.ThinkCli", who, detail);
        }

        // ---- listening ----
        public static string Listening(RimlingSettings s)
        {
            if (s.billingPath == BillingPath.None || !MicSupported || !s.voiceInputEnabled || s.micUnavailable || s.hearingProvider == HearingProvider.Off)
                return T("Rimling.UI.S2.Sum.HearTyping");
            string label = null;
            try { label = RimlingServices.Voice?.ActiveHearingEngineLabel; } catch (Exception e) { UiLog.Warn("hearing label", e); }
            if (!string.IsNullOrEmpty(label)) return label;
            // Same order as the voice module's Auto choice: own service on the custom path, else OpenRouter.
            switch (s.hearingProvider)
            {
                case HearingProvider.OpenRouter:
                    return s.HasOpenRouterKey ? T("Rimling.UI.S2.Sum.HearOr") : T("Rimling.UI.S2.Sum.HearMissing");
                case HearingProvider.Custom:
                    return !string.IsNullOrEmpty(s.customSttBaseUrl) ? T("Rimling.UI.S2.Sum.HearCustom") : T("Rimling.UI.S2.Sum.HearMissing");
            }
            if (s.billingPath == BillingPath.Custom && !string.IsNullOrEmpty(s.customSttBaseUrl)) return T("Rimling.UI.S2.Sum.HearCustom");
            if (s.HasOpenRouterKey) return T("Rimling.UI.S2.Sum.HearOr");
            return T("Rimling.UI.S2.Sum.HearMissing");
        }

        // ---- speaking ----
        public static string Speaking(RimlingSettings s)
        {
            string label = null;
            try { label = RimlingServices.Voice?.ActiveSpeechEngineLabel; } catch (Exception e) { UiLog.Warn("speech label", e); }
            if (!string.IsNullOrEmpty(label)) return label;
            switch (s.voiceOutput)
            {
                case VoiceOutput.Off: return T("Rimling.UI.S2.Sum.Off");
                case VoiceOutput.Babble: return T("Rimling.UI.S2.Sum.SpeakBabble");
            }
            if (s.billingPath == BillingPath.None) return T("Rimling.UI.S2.Sum.SpeakBabble");
            switch (s.speechProvider)
            {
                case SpeechProvider.OpenRouter: return T("Rimling.UI.S2.Sum.SpeakOr");
                case SpeechProvider.Custom: return T("Rimling.UI.S2.Sum.SpeakCustom");
                case SpeechProvider.System: return T("Rimling.UI.S2.Sum.SpeakSystem");
                case SpeechProvider.Off: return T("Rimling.UI.S2.Sum.Off");
            }
            // Auto: own service on the custom path, OpenRouter as soon as a key is there, else the computer voice.
            if (s.billingPath == BillingPath.Custom && !string.IsNullOrEmpty(s.customTtsBaseUrl)) return T("Rimling.UI.S2.Sum.SpeakCustom");
            if (s.HasOpenRouterKey) return T("Rimling.UI.S2.Sum.SpeakOr");
            return T("Rimling.UI.S2.Sum.SpeakSystem");
        }

        // "anthropic/claude-sonnet-4.5" -> "claude-sonnet-4.5" (the provider part only adds noise in one line).
        static string ShortModel(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            int slash = id.LastIndexOf('/');
            string m = slash >= 0 && slash < id.Length - 1 ? id.Substring(slash + 1) : id;
            return SafeText(m.Length > 40 ? m.Substring(0, 40) + "…" : m);
        }

        // ---- drawing ----
        // One wrapped line in small font; used at the top of the settings page.
        public static float Height(RimlingSettings s, float width)
        {
            var old = Text.Font;
            Text.Font = GameFont.Tiny;
            float h = Text.CalcHeight(Line(s), width);
            Text.Font = old;
            return h;
        }

        public static void Draw(Rect r, RimlingSettings s)
        {
            var old = Text.Font;
            Text.Font = GameFont.Tiny;
            LabelColored(r, Line(s), Accent);
            Text.Font = old;
        }

        // Three lines with a title; used on the last page of the setup assistant.
        public static void DrawBlock(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.UI.S2.Sum.Title"));
            l.Label(T("Rimling.UI.S2.Sum.Thinking", Thinking(s)));
            l.Label(T("Rimling.UI.S2.Sum.Listening", Listening(s)));
            l.Label(T("Rimling.UI.S2.Sum.Speaking", Speaking(s)));
            Note(l, T("Rimling.UI.S2.Setup.SummaryNote"));
        }
    }
}
