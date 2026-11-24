using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.Voice
{
    // IVoiceService implementation: speech output (TTS / babble / off), microphone input (push-to-talk → STT →
    // Brain), SFX, microphone probe and voice test. Public methods may be called from any thread; work is
    // marshalled to the main thread. Everything is null-safe in the main menu (no game/map needed).
    public sealed class VoiceService : IVoiceService
    {
        enum MicMode { None, Listening, Probing }

        const float ProbeSeconds = 1.5f;
        const float MaxListenSeconds = 28f;          // the mic buffer is 30 s; stop before it wraps
        const float MinPressSeconds = 0.3f;          // shorter presses are treated as accidental taps
        const float MinSpeechSeconds = 0.3f;
        // Pure digital silence can also come from a working microphone: a short press before the device delivered
        // anything (Bluetooth headsets switching modes) or a noise gate / virtual device while nobody speaks.
        // Voice input is only switched off after several long silent recordings in a row (or a failed mic test).
        const float SilentCountsFromSeconds = 1.5f;
        const int SilentRecordingsBeforeOff = 3;

        readonly AudioPlayer player = new AudioPlayer();
        readonly SpeechQueue speech = new SpeechQueue();
        readonly MicRecorder mic = new MicRecorder();
        readonly PushToTalk ptt = new PushToTalk();

        MicMode micMode;
        bool transcribing;
        int silentRecordings;        // long, completely silent recordings in a row (MAIN THREAD)
        Action<bool, string> probeCallback;
        CancellationTokenSource sttCts;

        static RimlingSettings S => RimlingMod.Settings;
        static bool OnMain => RimlingMainThread.IsMainThread;

        // ---------- state ----------

        // Snapshots refreshed every frame, so these are safe to read from any thread.
        // Both volatile: a plain float written after the volatile bool would not be covered by its release fence.
        volatile bool speakingSnapshot;
        volatile float levelSnapshot;

        public bool IsListening => micMode == MicMode.Listening;
        public bool IsTranscribing => transcribing;
        public bool IsSpeaking => OnMain ? speech.Active || player.VoicePlaying : speakingSnapshot;
        public float SpeakingLevel => OnMain ? player.Level : levelSnapshot;
        public string PushToTalkKeyLabel => ptt.KeyLabel;

        // ---------- lifecycle (called by VoiceModule on the main thread) ----------

        public void Tick()
        {
            try
            {
                player.Tick(Time.unscaledDeltaTime);
                // Hold queued speech while the microphone is open, so Rimling doesn't record itself.
                if (micMode == MicMode.None) speech.Tick(player);
                levelSnapshot = player.Level;
                speakingSnapshot = speech.Active || player.VoicePlaying;
                if (micMode == MicMode.Listening && mic.Elapsed >= MaxListenSeconds) StopListeningAndSubmit();
                else if (micMode == MicMode.Probing && mic.Elapsed >= ProbeSeconds) FinishProbe();
                ptt.Tick(this);
            }
            catch (Exception e) { VoiceLog.Exception("tick", "voice update", e); }
        }

        public void SlowTick()
        {
            try
            {
                player.ApplyVolumes();
                var s = S;
                if (micMode == MicMode.Listening && (!MicSupported || s == null || !s.voiceInputEnabled || !s.micConsentGiven)) CancelListening();
            }
            catch (Exception e) { VoiceLog.Exception("slowtick", "voice slow update", e); }
        }

        public void Shutdown()
        {
            try { speech.Clear(); } catch { }
            try { sttCts?.Cancel(); } catch { }
            try { mic.Abort(); } catch { }
            try { player.Destroy(); } catch { }
            micMode = MicMode.None;
        }

        // ---------- speaking ----------

        public void Speak(string text)
        {
            if (!OnMain) { RimlingMainThread.Enqueue(() => Speak(text)); return; }
            try
            {
                var s = S;
                if (s == null || string.IsNullOrWhiteSpace(text) || s.voiceOutput == VoiceOutput.Off) return;
                string clean = SpeechText.Sanitize(text, LinkWord());
                if (clean.Length == 0) return;
                float pitch = BabblePitch(s);
                if (s.voiceOutput == VoiceOutput.Babble)
                {
                    VoiceStatus.LogSpeech("babble sounds", "voice output is set to babble");
                    speech.Enqueue(BabbleUtterance(clean, pitch));
                    return;
                }

                string locale = LanguageCodes.CurrentLocale();
                var engine = VoiceEngines.ResolveTts(s, locale, out var why, out var reason);
                if (engine == null)
                {
                    VoiceStatus.LogSpeech("babble sounds (no voice available)", reason);
                    VoiceStatus.Notice("tts-none", "Rimling.Voice.NoVoiceBabble".Translate().Formatted(why ?? ""));
                    speech.Enqueue(BabbleUtterance(clean, pitch));
                    return;
                }
                if (engine.IsPaid && OverCap(s))
                {
                    VoiceLog.Warn("tts-cap", "spending cap reached – using babble instead of paid speech");
                    VoiceStatus.Notice("tts-cap", "Rimling.Voice.CapBabble".Translate());
                    speech.Enqueue(BabbleUtterance(clean, pitch));
                    return;
                }
                VoiceStatus.LogSpeech(engine.LogName, reason);
                speech.Enqueue(new Utterance { Chunks = SpeechText.SplitChunks(clean), Engine = engine, Language = locale, BabblePitch = pitch });
            }
            catch (Exception e) { VoiceLog.Exception("speak", "Speak", e); }
        }

        public void StopSpeaking()
        {
            if (!OnMain) { RimlingMainThread.Enqueue(StopSpeaking); return; }
            try { speech.Clear(); player.StopVoice(); }
            catch (Exception e) { VoiceLog.Exception("stop", "StopSpeaking", e); }
        }

        public void PlaySfx(string id)
        {
            if (!OnMain) { RimlingMainThread.Enqueue(() => PlaySfx(id)); return; }
            player.PlaySfx(id);
        }

        // ---- round 2 ----
        // Short translated labels ("OpenRouter · Gemini 3.8 Flash Lite TTS", "Computer voice (free)", …). MAIN THREAD,
        // cheap: recomputed at most once per second (see VoiceStatus); other threads get the last value.
        public string ActiveSpeechEngineLabel => VoiceStatus.SpeechLabel;
        public string ActiveHearingEngineLabel => VoiceStatus.HearingLabel;

        // Round 2 decision: no microphone on macOS at all (RimWorldMac.app has no microphone permission entry, so
        // macOS silently delivers zeros); the UI hides voice input there. Windows/Linux keep push-to-talk.
        // No real-time voice conversation on any platform.
        public bool MicrophoneSupportedOnThisPlatform => MicSupported;
        // RimWorld 1.7 (new engine) has no UnityEngine.Microphone at all: no voice input there on any platform.
#if RW17
        public static bool MicSupported => false;
        public const bool MicBlockedByGameEngine = true;
#else
        public static bool MicSupported => SystemTts.Os != SystemTts.HostOs.Mac;   // Os is detected in VoiceModule.Init
        public const bool MicBlockedByGameEngine = false;
#endif
        // Why there is no microphone here: the translated sentence for the game version (1.7) or for macOS.
        public static string NoMicWhy => (MicBlockedByGameEngine ? "Rimling.Voice.Why.NoMicEngine" : "Rimling.Voice.Why.MacNoMic").Translate();

        public void TestSpeech(string text, Action<bool, string> onDone)
        {
            if (!OnMain) { RimlingMainThread.Enqueue(() => TestSpeech(text, onDone)); return; }
            var cb = onDone ?? ((ok, msg) => { });
            try
            {
                var s = S;
                if (s == null) { cb(false, "Rimling.Voice.Tts.Off".Translate()); return; }
                if (string.IsNullOrWhiteSpace(text)) text = "Rimling.Voice.DefaultTestText".Translate();
                string clean = SpeechText.Sanitize(text, LinkWord());
                if (clean.Length == 0) clean = "Rimling.Voice.DefaultTestText".Translate();
                float pitch = BabblePitch(s);
                StopSpeaking();
                if (s.voiceOutput == VoiceOutput.Babble)
                {
                    speech.Enqueue(BabbleUtterance(clean, pitch));
                    cb(true, "Rimling.Voice.TestBabbleOk".Translate());
                    return;
                }
                string locale = LanguageCodes.CurrentLocale();
                var engine = VoiceEngines.ResolveTts(s, locale, out var why, out var reason);
                if (engine == null)
                {
                    VoiceStatus.LogSpeech("nothing (voice test)", reason);
                    cb(false, "Rimling.Voice.TestNoEngine".Translate().Formatted(why ?? ""));
                    return;
                }
                VoiceStatus.LogSpeech(engine.LogName, reason);
                string name = engine.DisplayName;
                speech.Enqueue(new Utterance
                {
                    Chunks = SpeechText.SplitChunks(clean),
                    Engine = engine,
                    Language = locale,
                    BabblePitch = pitch,
                    IsTest = true,
                    OnResult = (ok, msg) => cb(ok, ok ? (string)"Rimling.Voice.TestOk".Translate().Formatted(name)
                                                        : (string)"Rimling.Voice.TestFailed".Translate().Formatted(msg ?? "")),
                });
            }
            catch (Exception e)
            {
                VoiceLog.Exception("test", "TestSpeech", e);
                cb(false, "Rimling.Voice.TestFailed".Translate().Formatted(VoiceErrors.Clean(e.Message)));
            }
        }

        static Utterance BabbleUtterance(string clean, float pitch)
        {
            var u = new Utterance { BabblePitch = pitch };
            u.Chunks.Add(clean);
            var audio = SpeechQueue.BabbleAudio(clean, pitch);
            if (audio != null) u.Ready.Add(audio);
            return u;
        }

        static float BabblePitch(RimlingSettings s)
        {
            try
            {
                var skin = DefDatabase<CompanionSkinDef>.GetNamedSilentFail(s?.skin ?? "");
                if (skin != null && skin.babblePitch > 0.05f) return skin.babblePitch;
            }
            catch { }
            return 1f;
        }

        static string LinkWord()
        {
            try { return "Rimling.Voice.LinkWord".Translate(); } catch { return "link"; }
        }

        internal static bool OverCapNow(RimlingSettings s) => OverCap(s);

        static bool OverCap(RimlingSettings s)
        {
            var llm = RimlingServices.Llm;
            if (llm == null || s == null) return false;
            try
            {
                return (s.capUsdPerHour > 0f && llm.SpentLastHourUsd >= s.capUsdPerHour)
                    || (s.capUsdPerDay > 0f && llm.SpentTodayUsd >= s.capUsdPerDay);
            }
            catch { return false; }
        }

        // Spending caps for paid voice engines, same rule as chat (LlmService.CheckBudget). whyNot is player-facing.
        static bool WithinBudget(out string whyNot)
        {
            whyNot = null;
            var llm = RimlingServices.Llm;
            if (llm == null) return true;
            try
            {
                if (llm.CheckBudget("stt", out var err)) return true;
                const string prefix = "budget_reached: ";
                whyNot = err != null && err.StartsWith(prefix, StringComparison.Ordinal) ? err.Substring(prefix.Length) : err;
                return false;
            }
            catch (Exception e) { VoiceLog.Exception("stt-budget", "checking the spending cap", e); return true; }
        }

        // ---------- listening ----------

        public bool CanListen(out string whyNot)
        {
            whyNot = null;
            if (!MicSupported) { whyNot = NoMicWhy; return false; }
            var s = S;
            if (s == null || !s.voiceInputEnabled) { whyNot = "Rimling.Voice.Why.InputOff".Translate(); return false; }
            if (s.micUnavailable) { whyNot = (SystemTts.Os == SystemTts.HostOs.Mac ? "Rimling.Voice.Why.MacMic" : "Rimling.Voice.Why.MicBroken").Translate(); return false; }
            if (!s.micConsentGiven) { whyNot = "Rimling.Voice.Why.NoConsent".Translate(); return false; }
            if (micMode == MicMode.Listening) return true;
            if (micMode == MicMode.Probing || transcribing) { whyNot = "Rimling.Voice.Why.Busy".Translate(); return false; }
            if (MicRecorder.Devices.Length == 0) { whyNot = "Rimling.Voice.Why.NoDevice".Translate(); return false; }
            if (!VoiceEngines.HasStt(s, out bool off)) { whyNot = (off ? "Rimling.Voice.Why.SttOff" : "Rimling.Voice.Why.NoStt").Translate(); return false; }
            return true;
        }

        public void StartListening()
        {
            if (!OnMain) { RimlingMainThread.Enqueue(StartListening); return; }
            try
            {
                if (micMode != MicMode.None) return;
                if (!CanListen(out var why)) { VoiceFeedback.Notify(why, "question"); return; }
                StopSpeaking();   // don't record our own voice
                if (!mic.Start(S.micDevice, out var err))
                {
                    VoiceLog.Warn("mic-start", "microphone start failed: " + err);
                    VoiceFeedback.Notify("Rimling.Voice.MicStartFailed".Translate(), "sweat");
                    return;
                }
                micMode = MicMode.Listening;
                VoiceFeedback.SetActivity(CreatureActivity.Listening);
                player.PlaySfx("blip");
            }
            catch (Exception e)
            {
                VoiceLog.Exception("listen-start", "StartListening", e);
                mic.Abort(); micMode = MicMode.None;
            }
        }

        public void StopListeningAndSubmit()
        {
            if (!OnMain) { RimlingMainThread.Enqueue(StopListeningAndSubmit); return; }
            if (micMode != MicMode.Listening) return;
            try
            {
                float held = mic.Elapsed;
                var samples = mic.StopAndRead(out int rate, out int channels);
                micMode = MicMode.None;
                ptt.Reset();
                player.PlaySfx("pop");
                if (held < MinPressSeconds) { VoiceFeedback.SetActivity(CreatureActivity.Idle); return; }

                var stt = VoiceEngines.ResolveStt(S, out var why, out var reason);
                VoiceStatus.LogHearing(stt != null ? stt.LogName : "nothing", reason);
                if (stt == null) { VoiceFeedback.Notify(why, "question"); VoiceFeedback.SetActivity(CreatureActivity.Idle); return; }
                // Paid speech recognition respects the spending caps like chat and paid speech do.
                if (stt.IsPaid && !WithinBudget(out var budget))
                {
                    VoiceFeedback.Notify(budget, "sweat");
                    VoiceFeedback.SetActivity(CreatureActivity.Idle);
                    return;
                }
                string lang = LanguageCodes.CurrentIso();
                bool mac = SystemTts.Os == SystemTts.HostOs.Mac;
                transcribing = true;
                VoiceFeedback.SetActivity(CreatureActivity.Thinking);
                sttCts = new CancellationTokenSource();
                var token = sttCts.Token;
                stt.Cancel = token;
                Task.Run(() => ProcessRecording(samples, rate, channels, held, stt, lang, mac, token));
            }
            catch (Exception e)
            {
                VoiceLog.Exception("listen-stop", "StopListeningAndSubmit", e);
                micMode = MicMode.None; transcribing = false;
                VoiceFeedback.SetActivity(CreatureActivity.Idle);
            }
        }

        // WORKER: silence checks, resample to 16 kHz mono, trim, encode WAV, transcribe.
        void ProcessRecording(float[] samples, int rate, int channels, float held, SttEngineBase stt, string lang, bool mac, CancellationToken token)
        {
            try
            {
                if (samples == null || samples.Length == 0 || AudioUtil.IsAllZero(samples))
                {
                    RimlingMainThread.Enqueue(() => { if (transcribing) OnMicSilent(mac, held); });
                    return;
                }
                RimlingMainThread.Enqueue(() => silentRecordings = 0);   // the microphone delivers sound
                var mono = AudioUtil.DownmixToMono(samples, channels);
                if (rate != MicRecorder.TargetRate) mono = AudioUtil.Resample(mono, rate, MicRecorder.TargetRate);
                var voiced = AudioUtil.TrimSilence(mono, MicRecorder.TargetRate, 0.01f, 0.25f);
                if (voiced == null || voiced.Length < MinSpeechSeconds * MicRecorder.TargetRate)
                {
                    RimlingMainThread.Enqueue(() => { if (transcribing) Finish(null, "Rimling.Voice.HeardNothing", "question"); });
                    return;
                }
                AudioUtil.Normalize(voiced, 0.9f, 8f);
                var wav = AudioUtil.EncodeWav(voiced, MicRecorder.TargetRate, 1);
                var res = stt.Transcribe(wav, lang);
                var kind = stt.LastErrorKind;
                var detail = stt.LastErrorDetail;
                if (token.IsCancellationRequested) return;
                RimlingMainThread.Enqueue(() => OnTranscribed(res, kind, detail));
            }
            catch (Exception e)
            {
                VoiceLog.Exception("stt-worker", "processing recording", e);
                string msg = VoiceErrors.Clean(e.Message);
                RimlingMainThread.Enqueue(() => OnTranscribed(null, VoiceErrorKind.Provider, msg));
            }
        }

        void OnMicSilent(bool mac, float held)
        {
            transcribing = false;
            if (held < SilentCountsFromSeconds)
            {
                // too short to tell a blocked microphone from one that hadn't started yet
                VoiceFeedback.Notify("Rimling.Voice.HeardNothing".Translate(), "question");
            }
            else if (++silentRecordings >= SilentRecordingsBeforeOff)
            {
                silentRecordings = 0;
                SetMicAvailable(false);
                VoiceFeedback.Notify((mac ? "Rimling.Voice.Why.MacMic" : "Rimling.Voice.MicSilent").Translate(), "sweat");
            }
            else VoiceFeedback.Notify("Rimling.Voice.MicSilent".Translate(), "sweat");
            VoiceFeedback.SetActivity(CreatureActivity.Idle);
        }

        void Finish(string text, string key, string emote)
        {
            transcribing = false;
            VoiceFeedback.Notify(text ?? key.Translate(), emote);
            VoiceFeedback.SetActivity(CreatureActivity.Idle);
        }

        void OnTranscribed(SttResult r, VoiceErrorKind kind, string detail)
        {
            if (!transcribing) return;   // cancelled meanwhile
            transcribing = false;
            try
            {
                if (r != null && r.CostUsd > 0) RimlingServices.Llm?.RecordSpend(r.CostUsd, "stt");
                if (r == null || !r.Ok)
                {
                    if (kind == VoiceErrorKind.Cancelled) { VoiceFeedback.SetActivity(CreatureActivity.Idle); return; }
                    VoiceLog.Warn("stt-fail-" + kind, "speech recognition failed (" + kind + ": " + detail + ")");
                    Finish("Rimling.Voice.SttFailed".Translate().Formatted(VoiceErrors.Explain(kind, detail)), null, "sweat");
                    return;
                }
                string text = (r.Text ?? "").Trim();
                if (text.Length == 0 || IsNoiseTranscript(text)) { Finish(null, "Rimling.Voice.HeardNothing", "question"); return; }
                var brain = RimlingServices.Brain;
                if (brain == null)
                {
                    // No brain module: at least show what was understood.
                    VoiceFeedback.Notify(text, null, problem: false);
                    VoiceFeedback.SetActivity(CreatureActivity.Idle);
                    return;
                }
                brain.SubmitUserMessage(text, InputSource.Voice);
            }
            catch (Exception e)
            {
                VoiceLog.Exception("stt-done", "handing transcript to the brain", e);
                VoiceFeedback.SetActivity(CreatureActivity.Idle);
            }
        }

        // Some ASR models answer pure noise with filler like "..." or "[silence]".
        static bool IsNoiseTranscript(string t)
        {
            string s = t.Trim().Trim('.', '…', ' ', '"', '\'').ToLowerInvariant();
            if (s.Length == 0) return true;
            return s == "[silence]" || s == "(silence)" || s == "[blank_audio]" || s == "[music]" || s == "(music)" || s == "[noise]";
        }

        public void CancelListening()
        {
            if (!OnMain) { RimlingMainThread.Enqueue(CancelListening); return; }
            bool changed = false;
            Action<bool, string> pendingProbe = null;
            if (micMode == MicMode.Listening) { mic.Abort(); micMode = MicMode.None; changed = true; }
            else if (micMode == MicMode.Probing)
            {
                // Stops a running microphone test too; micUnavailable stays untouched (nothing was measured).
                try { mic.Abort(); } catch (Exception e) { VoiceLog.Exception("probe-abort", "aborting probe", e); }
                micMode = MicMode.None;
                pendingProbe = probeCallback;
                probeCallback = null;
                changed = true;
            }
            if (transcribing) { try { sttCts?.Cancel(); } catch { } transcribing = false; changed = true; }
            ptt.Reset();
            if (changed) VoiceFeedback.SetActivity(CreatureActivity.Idle);
            if (pendingProbe != null)
            {
                try { pendingProbe(false, "Rimling.Voice.ProbeCancelled".Translate()); }
                catch (Exception e) { VoiceLog.Exception("probe-cb", "probe callback", e); }
            }
        }

        // ---------- microphone probe ----------

        public void ProbeMicrophone(Action<bool, string> onDone)
        {
            if (!OnMain) { RimlingMainThread.Enqueue(() => ProbeMicrophone(onDone)); return; }
            var cb = onDone ?? ((ok, msg) => { });
            try
            {
                var s = S;
                if (!MicSupported) { cb(false, NoMicWhy); return; }
                if (micMode != MicMode.None || transcribing) { cb(false, "Rimling.Voice.ProbeBusy".Translate()); return; }
                if (s == null || !s.micConsentGiven) { cb(false, "Rimling.Voice.Why.NoConsent".Translate()); return; }
                if (MicRecorder.Devices.Length == 0) { cb(false, "Rimling.Voice.Why.NoDevice".Translate()); return; }
                StopSpeaking();
                if (!mic.Start(s.micDevice, out var err))
                {
                    VoiceLog.Warn("mic-start", "microphone start failed: " + err);
                    cb(false, "Rimling.Voice.MicStartFailed".Translate());
                    return;
                }
                micMode = MicMode.Probing;
                probeCallback = cb;
                VoiceFeedback.SetActivity(CreatureActivity.Listening);
            }
            catch (Exception e)
            {
                VoiceLog.Exception("probe", "ProbeMicrophone", e);
                mic.Abort(); micMode = MicMode.None;
                cb(false, "Rimling.Voice.MicStartFailed".Translate());
            }
        }

        void FinishProbe()
        {
            var cb = probeCallback;
            probeCallback = null;
            bool ok = false;
            float peak = 0f;
            try
            {
                var samples = mic.StopAndRead(out _, out _);
                ok = samples.Length > 0 && !AudioUtil.IsAllZero(samples);
                peak = AudioUtil.Peak(samples);
            }
            catch (Exception e) { VoiceLog.Exception("probe-read", "reading probe", e); }
            micMode = MicMode.None;
            VoiceFeedback.SetActivity(CreatureActivity.Idle);
            SetMicAvailable(ok);
            if (ok) silentRecordings = 0;
            string msg;
            if (ok) msg = (peak < 0.02f ? "Rimling.Voice.ProbeQuiet" : "Rimling.Voice.ProbeOk").Translate();
            else msg = (SystemTts.Os == SystemTts.HostOs.Mac ? "Rimling.Voice.Why.MacMic" : "Rimling.Voice.MicSilent").Translate();
            VoiceLog.Debug("mic probe: ok=" + ok + " peak=" + peak.ToString("0.000"));
            try { cb?.Invoke(ok, msg); } catch (Exception e) { VoiceLog.Exception("probe-cb", "probe callback", e); }
        }

        static void SetMicAvailable(bool ok)
        {
            var s = S;
            if (s == null || s.micUnavailable == !ok) return;
            s.micUnavailable = !ok;
            RimlingMod.SaveSettings();
        }
    }
}
