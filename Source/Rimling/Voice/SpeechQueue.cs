using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Rimling.Core;
using Verse;

namespace Rimling.Voice
{
    // One thing Rimling says: its text chunks, the engine synthesizing them on a worker thread, and the
    // audio blocks that are ready to play (in order).
    public sealed class Utterance
    {
        static int seq;
        public readonly int Id = Interlocked.Increment(ref seq);
        public List<string> Chunks = new List<string>();
        public TtsEngineBase Engine;                  // null = babble/pre-made audio only
        public string Language;                      // locale ("de_DE") for the engine
        public float BabblePitch = 1f;
        public bool IsTest;                           // TestSpeech: report back, never babble on failure
        public Action<bool, string> OnResult;         // MAIN THREAD callback (TestSpeech)
        public readonly CancellationTokenSource Cts = new CancellationTokenSource();

        // guarded by Gate (written by the worker, read by the main thread)
        public readonly object Gate = new object();
        public readonly List<TtsAudio> Ready = new List<TtsAudio>();
        public bool SynthDone;
        public int FailedAt = -1;
        public VoiceErrorKind FailKind;
        public string FailDetail;

        // main thread only
        public int Played;
        public bool Started;
        public bool Reported;
    }

    // Plays utterances one after another. Synthesis runs ahead on worker threads; the main thread (Tick) feeds
    // the voice AudioSource block by block, so sentence 1 plays while sentence 2 is still being generated.
    // If an engine fails mid-way, the rest of that utterance is babbled instead (except for tests).
    public sealed class SpeechQueue
    {
        const int MaxQueued = 3;
        readonly List<Utterance> items = new List<Utterance>();

        public bool Active => items.Count > 0;

        // MAIN THREAD
        public void Enqueue(Utterance u)
        {
            if (u == null) return;
            // Keep the queue short: drop the oldest utterances that have not started playing yet.
            while (items.Count >= MaxQueued)
            {
                int idx = items.FindIndex(x => !x.Started);
                if (idx < 0) idx = 0;
                var dropped = items[idx];
                items.RemoveAt(idx);
                Cancel(dropped, null);
            }
            items.Add(u);
            if (u.Engine != null) StartSynthesis(u);
            else lock (u.Gate) u.SynthDone = true;
        }

        static void StartSynthesis(Utterance u)
        {
            u.Engine.Cancel = u.Cts.Token;
            Task.Run(() => SynthesizeAll(u));
        }

        // WORKER
        static void SynthesizeAll(Utterance u)
        {
            try
            {
                for (int i = 0; i < u.Chunks.Count; i++)
                {
                    if (u.Cts.IsCancellationRequested) break;
                    TtsAudio a = null;
                    try { a = u.Engine.Synthesize(u.Chunks[i], null, u.Language); }
                    catch (Exception e) { u.Engine.LastErrorKind = VoiceErrorKind.Provider; u.Engine.LastErrorDetail = VoiceErrors.Clean(e.Message); }
                    if (u.Cts.IsCancellationRequested) break;
                    if (a == null || a.Samples == null || a.Samples.Length == 0)
                    {
                        lock (u.Gate)
                        {
                            u.FailedAt = i;
                            u.FailKind = u.Engine.LastErrorKind == VoiceErrorKind.None ? VoiceErrorKind.NoAudio : u.Engine.LastErrorKind;
                            u.FailDetail = u.Engine.LastErrorDetail;
                        }
                        break;
                    }
                    double cost = a.CostUsd;
                    if (cost > 0) RimlingMainThread.Enqueue(() => { try { RimlingServices.Llm?.RecordSpend(cost, "tts"); } catch (Exception e) { VoiceLog.Exception("spend", "RecordSpend", e); } });
                    lock (u.Gate) u.Ready.Add(a);
                }
            }
            catch (Exception e) { VoiceLog.Exception("tts-worker", "speech synthesis", e); }
            finally { lock (u.Gate) u.SynthDone = true; }
        }

        // MAIN THREAD, every frame.
        public void Tick(AudioPlayer player)
        {
            if (items.Count == 0 || player == null || player.VoicePlaying) return;
            var head = items[0];
            TtsAudio next = null;
            bool done, failed;
            lock (head.Gate)
            {
                if (head.Played < head.Ready.Count) next = head.Ready[head.Played];
                done = head.SynthDone && head.Played >= head.Ready.Count;
                failed = head.FailedAt >= 0;
            }
            if (next != null)
            {
                head.Played++;
                head.Started = true;
                bool ok = player.PlayVoice(next);
                if (!head.Reported && head.OnResult != null)
                {
                    head.Reported = true;
                    Report(head, ok, ok ? null : VoiceErrors.Explain(VoiceErrorKind.Unsupported, null));
                }
                return;
            }
            if (!done) return;   // waiting for the worker

            items.RemoveAt(0);
            if (failed && !head.Cts.IsCancellationRequested)
            {
                string why = VoiceErrors.Explain(head.FailKind, head.FailDetail);
                VoiceLog.Warn("tts-fail-" + head.FailKind, "speech output failed (" + head.FailKind + ": " + head.FailDetail + ")" + (head.IsTest ? "" : " – babbling instead"));
                if (!head.Reported && head.OnResult != null) { head.Reported = true; Report(head, false, why); }
                if (!head.IsTest)
                {
                    // Tell the player (throttled) instead of babbling without explanation.
                    if (head.FailKind != VoiceErrorKind.Cancelled)
                    {
                        try { VoiceStatus.Notice("tts-fail-" + head.FailKind, "Rimling.Voice.SpeechFailedBabble".Translate().Formatted(why)); }
                        catch (Exception e) { VoiceLog.Exception("tts-notice", "speech failure notice", e); }
                    }
                    var rest = string.Join(" ", head.Chunks.GetRange(head.FailedAt, head.Chunks.Count - head.FailedAt));
                    var babble = BabbleAudio(rest, head.BabblePitch);
                    if (babble != null) player.PlayVoice(babble);
                }
            }
            else if (!head.Reported && head.OnResult != null)
            {
                head.Reported = true;
                Report(head, false, VoiceErrors.Explain(VoiceErrorKind.NoAudio, null));
            }
        }

        static void Report(Utterance u, bool ok, string message)
        {
            try { u.OnResult?.Invoke(ok, message); }
            catch (Exception e) { VoiceLog.Exception("tts-callback", "speech result callback", e); }
        }

        public static TtsAudio BabbleAudio(string text, float pitch)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var samples = Babble.Synthesize(text, pitch, text.GetHashCode());
            if (samples == null || samples.Length == 0) return null;
            return new TtsAudio { Samples = samples, SampleRate = Babble.SampleRate, Channels = 1 };
        }

        // MAIN THREAD: cancels everything (synthesis + pending audio). message → test callbacks.
        public void Clear(string message = null)
        {
            var copy = items.ToArray();      // callbacks may enqueue again
            items.Clear();
            foreach (var u in copy) Cancel(u, message);
        }

        static void Cancel(Utterance u, string message)
        {
            try { u.Cts.Cancel(); } catch { }
            if (!u.Reported && u.OnResult != null) { u.Reported = true; Report(u, false, message ?? VoiceErrors.Explain(VoiceErrorKind.Cancelled, null)); }
        }
    }
}
