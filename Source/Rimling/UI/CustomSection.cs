using Rimling.Core;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // "Choose providers myself": any OpenAI-compatible service for thinking, listening and speaking.
    // Shared by wizard step 3c and the settings tab "Custom".
    public static class CustomSection
    {
        static bool showTextKey, showSttKey, showTtsKey;
        static string contextBuffer, outputBuffer;

        public static void Draw(Listing_Standard l, RimlingSettings s, bool wizard)
        {
            l.Label(T("Rimling.UI.Custom.Intro"));
            Note(l, T("Rimling.UI.Custom.Examples"));
            CustomPresets.DrawRow(l, s);

            // Thinking: changes reset the chat backend. Listening/speaking: voice only, the chat keeps running.
            SubHeader(l, T("Rimling.UI.Custom.TextTitle"));
            Field(l, "custom.text.url", T("Rimling.UI.Custom.BaseUrl"), ref s.customTextBaseUrl, "https://api.openai.com/v1", false);
            Secret(l, ref s.customTextKey, ref showTextKey, false);
            Field(l, "custom.text.model", T("Rimling.UI.Custom.Model"), ref s.customTextModel, T("Rimling.UI.Custom.TextModelHint"), false);
            int context = s.customContextTokens, output = s.customMaxOutputTokens;
            l.TextFieldNumericLabeled(T("Rimling.UI.Custom.ContextTokens"), ref context, ref contextBuffer, 4096, 4000000);
            l.TextFieldNumericLabeled(T("Rimling.UI.Custom.OutputTokens"), ref output, ref outputBuffer, 256, 1000000);
            if (context != s.customContextTokens || output != s.customMaxOutputTokens)
            { s.customContextTokens = context; s.customMaxOutputTokens = output; SettingsApplier.MarkApi(); }
            DrawLocalModelFacts(l, s);
            Note(l, T("Rimling.UI.Custom.ReasoningParameter"));
            foreach (string parameter in new[] { "", "reasoning_effort", "reasoning" })
                if (l.RadioButton(parameter.Length == 0 ? T("Rimling.UI.Custom.NoReasoningParameter") : parameter, s.customReasoningParameter == parameter) && s.customReasoningParameter != parameter)
                { s.customReasoningParameter = parameter; SettingsApplier.MarkApi(); }
            if (string.IsNullOrEmpty(s.customTextBaseUrl) || string.IsNullOrEmpty(s.customTextModel))
                Note(l, T("Rimling.UI.Custom.TextMissing"), Warn);
            ConnectionTest.DrawRow(l, s, BillingPath.Custom);

            // Listening only matters with a microphone (none on macOS).
            if (MicSupported)
            {
                SubHeader(l, T("Rimling.UI.Custom.SttTitle"));
                Note(l, T("Rimling.UI.Custom.OptionalNote"));
                Field(l, "custom.stt.url", T("Rimling.UI.Custom.BaseUrl"), ref s.customSttBaseUrl, "https://api.openai.com/v1", true);
                Secret(l, ref s.customSttKey, ref showSttKey, true);
                Field(l, "custom.stt.model", T("Rimling.UI.Custom.Model"), ref s.customSttModel, "whisper-1", true);
            }

            SubHeader(l, T("Rimling.UI.Custom.TtsTitle"));
            Note(l, T("Rimling.UI.Custom.OptionalNote"));
            Field(l, "custom.tts.url", T("Rimling.UI.Custom.BaseUrl"), ref s.customTtsBaseUrl, "https://api.openai.com/v1", true);
            Secret(l, ref s.customTtsKey, ref showTtsKey, true);
            Field(l, "custom.tts.model", T("Rimling.UI.Custom.Model"), ref s.customTtsModel, "tts-1", true);
            Field(l, "custom.tts.voice", T("Rimling.UI.Custom.Voice"), ref s.customTtsVoice, "alloy", true);
        }

        // A model on this computer: what its server (LM Studio / Ollama) says, refreshed while this section is drawn
        // (loopback only, at most every 15 s). Only problems are shown: too little context, no tool support.
        static void DrawLocalModelFacts(Listing_Standard l, RimlingSettings s)
        {
            if (Llm.LocalServerCheck.LocalRoot(s.customTextBaseUrl) == null || string.IsNullOrWhiteSpace(s.customTextModel)) return;
            Llm.LocalServerCheck.Touch(s);
            var f = Llm.LocalServerCheck.Cached(s);
            if (f == null || !f.Found) return;
            int need = Llm.LocalServerCheck.NeedFor(s);
            if (Llm.LocalModelInfo.Judge(f, need) == Llm.ContextVerdict.TooSmall)
                Note(l, T("Rimling.Llm.Local.ContextNotice", f.Server, Llm.LocalModelInfo.RunningContext(f), need), Bad);
            else if (Llm.LocalModelInfo.DefaultContextHint(f))
                Note(l, T("Rimling.Llm.Local.ContextDefaultNotice", f.Server, Llm.LocalModelInfo.OllamaDefaultContext, need), Warn);
            if (f.Tools == false) Note(l, T("Rimling.Up.Test.ServerNoTools", f.Server) + " " + T("Rimling.Up.Test.ToolAdvice"), Warn);
        }

        static void Mark(bool voiceOnly)
        {
            if (voiceOnly) SettingsApplier.MarkVoice();
            else SettingsApplier.MarkApi();
        }

        static void Field(Listing_Standard l, string id, string caption, ref string value, string example, bool voiceOnly)
        {
            if (TrimmedTextRow(l, id, caption, ref value, 0.3f)) Mark(voiceOnly);
            Note(l, "      " + T("Rimling.UI.Custom.Example", example));
        }

        static void Secret(Listing_Standard l, ref string value, ref bool show, bool voiceOnly)
        {
            string nv = SecretRow(l, T("Rimling.UI.Custom.Key"), value, ref show, 0.3f);
            if (nv != (value ?? "")) { value = nv; Mark(voiceOnly); }
            Note(l, "      " + T("Rimling.UI.Custom.KeyNote"));
        }
    }
}
