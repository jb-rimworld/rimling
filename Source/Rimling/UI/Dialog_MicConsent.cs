using System;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // Asked once before the microphone is used: what is recorded, when, and where it goes.
    public class Dialog_MicConsent : Window
    {
        readonly Action onAccepted;
        Vector2 scroll;
        string body, bodyService;
        LoadedLanguage bodyLang;
        float bodyHeight = -1f, bodyWidth = -1f;

        public override Vector2 InitialSize => new Vector2(560f, 440f);

        public Dialog_MicConsent(Action onAccepted)
        {
            this.onAccepted = onAccepted;
            doCloseX = true;
            absorbInputAroundWindow = true;
            closeOnClickedOutside = false;
            closeOnAccept = false;
            forcePause = true;
        }

        static string ListeningService(RimlingSettings s)
        {
            // Same order as Voice/VoiceEngines.HearingRoute (Auto): own server when text runs there too, else
            // OpenRouter when a key is set, else the own server if one is set.
            bool hasCustom = !string.IsNullOrWhiteSpace(s.customSttBaseUrl);
            if (s.hearingProvider == HearingProvider.Custom) return T("Rimling.UI.Mic.ServiceCustom");
            if (s.hearingProvider == HearingProvider.Auto)
            {
                if (hasCustom && s.billingPath == BillingPath.Custom) return T("Rimling.UI.Mic.ServiceCustom");
                if (!s.HasOpenRouterKey && hasCustom) return T("Rimling.UI.Mic.ServiceCustom");
            }
            return T("Rimling.UI.Mic.ServiceOpenRouter");
        }

        public override void DoWindowContents(Rect inRect)
        {
            var s = RimlingMod.Settings;
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, inRect.width - 30f, 34f), T("Rimling.UI.Mic.Title"));
            Text.Font = GameFont.Small;

            // Built once (and again only if the service or language changes), not every frame.
            string service = s != null ? ListeningService(s) : T("Rimling.UI.Mic.ServiceOpenRouter");
            var lang = LanguageDatabase.activeLanguage;
            if (body == null || !ReferenceEquals(service, bodyService) || !ReferenceEquals(lang, bodyLang))
            {
                bodyService = service; bodyLang = lang; bodyWidth = -1f;
                body = T("Rimling.UI.Mic.Body", service)
                       + "\n\n" + T("Rimling.UI.Mic.Privacy", service)
                       + "\n\n" + T("Rimling.UI.Mic.MacNote");
            }
            var outRect = new Rect(0f, 42f, inRect.width, inRect.height - 42f - 46f);
            float textW = outRect.width - 16f;
            if (Mathf.Abs(textW - bodyWidth) > 0.5f) { bodyWidth = textW; bodyHeight = Text.CalcHeight(body, textW); }
            var view = new Rect(0f, 0f, textW, Mathf.Max(bodyHeight, outRect.height - 2f));
            Widgets.BeginScrollView(outRect, ref scroll, view);
            try { Widgets.Label(new Rect(0f, 0f, view.width, bodyHeight), body); }
            finally { Widgets.EndScrollView(); }

            float by = inRect.height - 38f;
            if (Widgets.ButtonText(new Rect(0f, by, inRect.width / 2f - 6f, 38f), T("Rimling.UI.Mic.No"))) Close();
            if (Widgets.ButtonText(new Rect(inRect.width / 2f + 6f, by, inRect.width / 2f - 6f, 38f), T("Rimling.UI.Mic.Yes")))
            {
                if (s != null)
                {
                    s.micConsentGiven = true;
                    s.voiceInputEnabled = true;
                    SettingsApplier.MarkSave();
                    SettingsApplier.Flush(true);
                }
                Close();
                try { onAccepted?.Invoke(); } catch (Exception e) { UiLog.Warn("mic consent", e); }
            }
        }
    }
}
