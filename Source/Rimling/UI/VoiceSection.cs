using System;
using Rimling.Voice;
using System.Collections.Generic;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // Voice output (off / babble / real voice) and microphone input. Shared by wizard step 4 and settings.
    // Round 2: on macOS there is no microphone at all, so every microphone option is hidden there (MicSupported).
    public static class VoiceSection
    {
        static string testMsg; static bool testOk; static bool testing;
        static string micMsg; static bool micOk; static bool micTesting;

        // Plain explanation of which engine "real voice" would use right now.
        public static string SpeechEngineText(RimlingSettings s)
        {
            switch (s.speechProvider)
            {
                case SpeechProvider.OpenRouter: return T("Rimling.UI.Voice.EngineOpenRouter");
                case SpeechProvider.Custom: return T("Rimling.UI.Voice.EngineCustom");
                case SpeechProvider.System: return T("Rimling.UI.Voice.EngineSystem");
                case SpeechProvider.Off: return T("Rimling.UI.Voice.EngineOff");
            }
            if (s.billingPath == BillingPath.Custom && !string.IsNullOrEmpty(s.customTtsBaseUrl)) return T("Rimling.UI.Voice.EngineCustom");
            if (!string.IsNullOrEmpty(s.openRouterKey)) return T("Rimling.UI.Voice.EngineOpenRouter");
            return T("Rimling.UI.Voice.EngineSystem");
        }

        public static void Draw(Listing_Standard l, RimlingSettings s, bool wizard)
        {
            var voice = RimlingServices.Voice;

            // ---- output ----
            SubHeader(l, T("Rimling.UI.Voice.OutTitle"));
            OutputRadio(l, s, VoiceOutput.Off);
            OutputRadio(l, s, VoiceOutput.Babble);
            OutputRadio(l, s, VoiceOutput.Speech);
            if (s.voiceOutput == VoiceOutput.Speech)
            {
                // What really speaks right now (voice module); the plain explanation of the setting below it.
                string active = null;
                try { active = voice?.ActiveSpeechEngineLabel; } catch (Exception e) { UiLog.Warn("speech label", e); }
                if (!string.IsNullOrEmpty(active)) Note(l, "      " + T("Rimling.UI.S2.Voice.ActiveNow", active), Accent);
                Note(l, "      " + SpeechEngineText(s), string.IsNullOrEmpty(active) ? Accent : Grey);
                var r = l.GetRect(30f);
                if (Button(r.LeftPart(0.4f), testing ? T("Rimling.UI.Voice.Testing") : T("Rimling.UI.Voice.Test"), voice != null && !testing, voice == null ? T("Rimling.UI.Voice.NoVoice") : null))
                {
                    testing = true; testMsg = null;
                    SettingsApplier.Flush(true);
                    try
                    {
                        // The voice service answers with a complete sentence (which voice was used, or what went
                        // wrong), so it is shown as it is.
                        voice.TestSpeech(T("Rimling.UI.Voice.Sample"), (ok, msg) =>
                        {
                            testing = false; testOk = ok;
                            testMsg = !string.IsNullOrEmpty(msg) ? msg : ok ? T("Rimling.UI.Voice.TestOk") : T("Rimling.UI.Voice.TestFail", "?");
                        });
                    }
                    catch (Exception e) { testing = false; testOk = false; testMsg = T("Rimling.UI.Voice.TestFail", e.Message); UiLog.Warn("test speech", e); }
                }
                if (!string.IsNullOrEmpty(testMsg)) Note(l, testMsg, testOk ? Good : Bad);
            }

            if (!wizard)
            {
                float vv = l.SliderLabeled(T("Rimling.UI.Voice.Volume", Mathf.RoundToInt(s.voiceVolume * 100f)), s.voiceVolume, 0f, 1f, 0.5f);
                if (Math.Abs(vv - s.voiceVolume) > 0.004f) { s.voiceVolume = vv; SettingsApplier.MarkSave(); }
                float sv = l.SliderLabeled(T("Rimling.UI.Voice.SfxVolume", Mathf.RoundToInt(s.sfxVolume * 100f)), s.sfxVolume, 0f, 1f, 0.5f);
                if (Math.Abs(sv - s.sfxVolume) > 0.004f) { s.sfxVolume = sv; SettingsApplier.MarkSave(); }

                var pr = l.GetRect(28f);
                Widgets.Label(pr.LeftPart(0.5f), T("Rimling.UI.Voice.SpeechProvider"));
                if (Widgets.ButtonText(pr.RightPart(0.5f), T("Rimling.UI.SpeechProvider." + s.speechProvider)))
                {
                    var opts = new List<FloatMenuOption>();
                    foreach (SpeechProvider p in Enum.GetValues(typeof(SpeechProvider)))
                    {
                        var pp = p;
                        opts.Add(new FloatMenuOption(T("Rimling.UI.SpeechProvider." + p), () => { s.speechProvider = pp; SettingsApplier.MarkVoice(); }));
                    }
                    Find.WindowStack.Add(new FloatMenu(opts));
                }
                if (MicSupported)
                {
                    var hr = l.GetRect(28f);
                    Widgets.Label(hr.LeftPart(0.5f), T("Rimling.UI.Voice.HearingProvider"));
                    if (Widgets.ButtonText(hr.RightPart(0.5f), T("Rimling.UI.HearingProvider." + s.hearingProvider)))
                    {
                        var opts = new List<FloatMenuOption>();
                        foreach (HearingProvider p in Enum.GetValues(typeof(HearingProvider)))
                        {
                            var pp = p;
                            opts.Add(new FloatMenuOption(T("Rimling.UI.HearingProvider." + p), () => { s.hearingProvider = pp; SettingsApplier.MarkVoice(); }));
                        }
                        Find.WindowStack.Add(new FloatMenu(opts));
                    }
                }
                Note(l, T("Rimling.UI.Voice.ProviderNote"));
                if (TrimmedTextRow(l, "voice.language", T("Rimling.UI.Voice.Language"), ref s.language, 0.5f)) SettingsApplier.MarkSave();
                Note(l, T("Rimling.UI.Voice.LanguageNote", s.EffectiveLanguageName()));
            }

            // ---- input (not on macOS) ----
            if (!MicSupported) return;
            SubHeader(l, T("Rimling.UI.Voice.InTitle"));
            bool mic = s.voiceInputEnabled;
            bool before = mic;
            l.CheckboxLabeled(T("Rimling.UI.Voice.MicEnable"), ref mic);
            if (mic != before)
            {
                if (mic && !s.micConsentGiven)
                    Find.WindowStack.Add(new Dialog_MicConsent(null));
                else { s.voiceInputEnabled = mic; SettingsApplier.MarkSave(); }
            }
            if (s.voiceInputEnabled)
            {
                Note(l, T("Rimling.UI.Voice.HowToTalk"));
                if (s.micUnavailable)
                {
                    Note(l, T("Rimling.UI.Voice.MicUnavailable"), Warn);
                    if (Widgets.ButtonText(l.GetRect(28f).LeftPart(0.4f), T("Rimling.UI.Voice.TryAgain")))
                    { s.micUnavailable = false; micMsg = null; SettingsApplier.MarkSave(); }
                }
                var r = l.GetRect(30f);
                bool can = voice != null && s.micConsentGiven && !micTesting;
                if (Button(r.LeftPart(0.4f), micTesting ? T("Rimling.UI.Voice.MicTesting") : T("Rimling.UI.Voice.MicTest"), can, voice == null ? T("Rimling.UI.Voice.NoVoice") : T("Rimling.UI.Voice.MicTestTip")))
                {
                    micTesting = true; micMsg = null;
                    try
                    {
                        // Shown as it is: the service also reports "works, but very quiet", "already listening" or
                        // "cancelled", which are not microphone failures.
                        voice.ProbeMicrophone((ok, msg) =>
                        {
                            micTesting = false; micOk = ok;
                            micMsg = !string.IsNullOrEmpty(msg) ? msg : ok ? T("Rimling.UI.Voice.MicOk") : T("Rimling.UI.Voice.MicFail", "?");
                        });
                    }
                    catch (Exception e) { micTesting = false; micOk = false; micMsg = T("Rimling.UI.Voice.MicFail", e.Message); UiLog.Warn("probe mic", e); }
                }
                if (!string.IsNullOrEmpty(micMsg)) Note(l, micMsg, micOk ? Good : Bad);
                if (!wizard) DrawDevice(l, s);
            }
        }

        static void OutputRadio(Listing_Standard l, RimlingSettings s, VoiceOutput v)
        {
            if (l.RadioButton(VoiceOutputLabel(v), s.voiceOutput == v, 8f) && s.voiceOutput != v)
            {
                s.voiceOutput = v;
                SettingsApplier.MarkSave();
                try { if (v == VoiceOutput.Off) RimlingServices.Voice?.StopSpeaking(); } catch { }
            }
            Note(l, "      " + T("Rimling.UI.VoiceOut." + v + ".Desc"));
        }

        static void DrawDevice(Listing_Standard l, RimlingSettings s)
        {
            var r = l.GetRect(28f);
            Widgets.Label(r.LeftPart(0.5f), T("Rimling.UI.Voice.Device"));
            if (Widgets.ButtonText(r.RightPart(0.5f), string.IsNullOrEmpty(s.micDevice) ? T("Rimling.UI.Voice.DeviceDefault") : s.micDevice))
            {
                var opts = new List<FloatMenuOption>
                {
                    new FloatMenuOption(T("Rimling.UI.Voice.DeviceDefault"), () => { s.micDevice = ""; SettingsApplier.MarkSave(); })
                };
                string[] devices = null;
                try { devices = MicRecorder.Devices; } catch (Exception e) { UiLog.Warn("mic devices", e); }
                if (devices != null)
                    foreach (var d in devices)
                    {
                        var dd = d;
                        opts.Add(new FloatMenuOption(d, () => { s.micDevice = dd; SettingsApplier.MarkSave(); }));
                    }
                Find.WindowStack.Add(new FloatMenu(opts));
            }
        }
    }
}
