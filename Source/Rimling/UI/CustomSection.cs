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

        public static void Draw(Listing_Standard l, RimlingSettings s, bool wizard)
        {
            l.Label(T("Rimling.UI.Custom.Intro"));
            Note(l, T("Rimling.UI.Custom.Examples"));

            // Thinking: changes reset the chat backend. Listening/speaking: voice only, the chat keeps running.
            SubHeader(l, T("Rimling.UI.Custom.TextTitle"));
            Field(l, "custom.text.url", T("Rimling.UI.Custom.BaseUrl"), ref s.customTextBaseUrl, "https://api.openai.com/v1", false);
            Secret(l, ref s.customTextKey, ref showTextKey, false);
            Field(l, "custom.text.model", T("Rimling.UI.Custom.Model"), ref s.customTextModel, T("Rimling.UI.Custom.TextModelHint"), false);
            if (string.IsNullOrEmpty(s.customTextBaseUrl) || string.IsNullOrEmpty(s.customTextModel))
                Note(l, T("Rimling.UI.Custom.TextMissing"), Warn);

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
