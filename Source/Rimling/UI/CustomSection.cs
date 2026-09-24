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

            SubHeader(l, T("Rimling.UI.Custom.TextTitle"));
            Field(l, T("Rimling.UI.Custom.BaseUrl"), ref s.customTextBaseUrl, "https://api.openai.com/v1");
            Secret(l, ref s.customTextKey, ref showTextKey);
            Field(l, T("Rimling.UI.Custom.Model"), ref s.customTextModel, T("Rimling.UI.Custom.TextModelHint"));
            if (string.IsNullOrEmpty(s.customTextBaseUrl) || string.IsNullOrEmpty(s.customTextModel))
                Note(l, T("Rimling.UI.Custom.TextMissing"), Warn);

            SubHeader(l, T("Rimling.UI.Custom.SttTitle"));
            Note(l, T("Rimling.UI.Custom.OptionalNote"));
            Field(l, T("Rimling.UI.Custom.BaseUrl"), ref s.customSttBaseUrl, "https://api.openai.com/v1");
            Secret(l, ref s.customSttKey, ref showSttKey);
            Field(l, T("Rimling.UI.Custom.Model"), ref s.customSttModel, "whisper-1");

            SubHeader(l, T("Rimling.UI.Custom.TtsTitle"));
            Note(l, T("Rimling.UI.Custom.OptionalNote"));
            Field(l, T("Rimling.UI.Custom.BaseUrl"), ref s.customTtsBaseUrl, "https://api.openai.com/v1");
            Secret(l, ref s.customTtsKey, ref showTtsKey);
            Field(l, T("Rimling.UI.Custom.Model"), ref s.customTtsModel, "tts-1");
            Field(l, T("Rimling.UI.Custom.Voice"), ref s.customTtsVoice, "alloy");
        }

        static void Field(Listing_Standard l, string caption, ref string value, string example)
        {
            string nv = TextRow(l, caption, value, 0.3f);
            if (nv != (value ?? "")) { value = nv.Trim(); SettingsApplier.MarkApi(); }
            Note(l, "      " + T("Rimling.UI.Custom.Example", example));
        }

        static void Secret(Listing_Standard l, ref string value, ref bool show)
        {
            string nv = SecretRow(l, T("Rimling.UI.Custom.Key"), value, ref show, 0.3f);
            if (nv != (value ?? "")) { value = nv; SettingsApplier.MarkApi(); }
            Note(l, "      " + T("Rimling.UI.Custom.KeyNote"));
        }
    }
}
