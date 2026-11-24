using System;
using System.Collections.Generic;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.Voice
{
    // Owns a hidden, persistent GameObject (DontDestroyOnLoad → survives main menu ↔ game scene loads) with two
    // plain 2D AudioSources: one for the voice (TTS/babble, one clip at a time) and one for SFX (overlapping
    // one-shots). MAIN THREAD ONLY.
    //
    // Volume: RimWorld applies the master slider globally via AudioListener.volume (Verse/PrefsData.Apply), so it
    // already scales these sources. On top we apply our own sliders; SFX additionally follow the game's
    // "interface" volume (Prefs.VolumeUI) like RimWorld's own UI sounds.
    public sealed class AudioPlayer
    {
        GameObject host;
        AudioSource voice, sfx;
        AudioClip currentClip;
        float[] currentSamples;
        int currentChannels = 1;
        float level;
        readonly Dictionary<string, AudioClip> sfxCache = new Dictionary<string, AudioClip>();

        public bool VoicePlaying => voice != null && voice.isPlaying;
        public float Level => level;

        public bool Ensure()
        {
            if (host != null && voice != null && sfx != null) return true;
            try
            {
                if (host == null)
                {
                    host = new GameObject("RimlingAudio");
                    host.hideFlags = HideFlags.HideInHierarchy;
                    UnityEngine.Object.DontDestroyOnLoad(host);
                }
                if (voice == null) voice = MakeSource(0);
                if (sfx == null) sfx = MakeSource(64);
                ApplyVolumes();
                return true;
            }
            catch (Exception e)
            {
                VoiceLog.Exception("audio-init", "creating audio sources failed", e);
                return false;
            }
        }

        AudioSource MakeSource(int priority)
        {
            var s = host.AddComponent<AudioSource>();
            s.playOnAwake = false;
            s.loop = false;
            s.spatialBlend = 0f;           // 2D: the creature lives in screen space
            s.priority = priority;         // voice is most important (0)
            s.dopplerLevel = 0f;
            s.ignoreListenerPause = true;
            s.bypassReverbZones = true;
            return s;
        }

        public void ApplyVolumes()
        {
            var st = RimlingMod.Settings;
            if (st == null) return;
            float ui = 1f;
            try { ui = Prefs.VolumeUI; } catch { }
            if (voice != null) voice.volume = Mathf.Clamp01(st.voiceVolume);
            if (sfx != null) sfx.volume = Mathf.Clamp01(st.sfxVolume) * Mathf.Clamp01(ui);
        }

        // Plays one audio block on the voice source, replacing whatever was playing.
        public bool PlayVoice(TtsAudio audio)
        {
            if (audio == null || audio.Samples == null || audio.Samples.Length == 0 || audio.SampleRate <= 0) return false;
            if (!Ensure()) return false;
            try
            {
                StopVoice();
                int ch = Math.Max(1, audio.Channels);
                int frames = audio.Samples.Length / ch;
                if (frames <= 0) return false;
                var clip = AudioClip.Create("RimlingVoice", frames, ch, audio.SampleRate, false);
                clip.SetData(audio.Samples, 0);
                currentClip = clip;
                currentSamples = audio.Samples;
                currentChannels = ch;
                ApplyVolumes();
                voice.clip = clip;
                voice.Play();
#if RW17
                voicePlayStartedAt = Time.realtimeSinceStartup;
#endif
                return true;
            }
            catch (Exception e)
            {
                VoiceLog.Exception("audio-play", "playing voice audio failed", e);
                ReleaseCurrent();
                return false;
            }
        }

        public void StopVoice()
        {
            try { if (voice != null && voice.isPlaying) voice.Stop(); } catch { }
            ReleaseCurrent();
        }

        void ReleaseCurrent()
        {
            if (voice != null && voice.clip == currentClip) voice.clip = null;
            if (currentClip != null) { try { UnityEngine.Object.Destroy(currentClip); } catch { } }
            currentClip = null;
            currentSamples = null;
        }

        public void PlaySfx(string id)
        {
            if (string.IsNullOrEmpty(id) || !Ensure()) return;
            try
            {
                if (!sfxCache.TryGetValue(id, out var clip) || clip == null)
                {
                    var samples = SfxLibrary.Generate(id);
                    if (samples == null) { VoiceLog.Debug("unknown sfx id '" + id + "'"); sfxCache[id] = null; return; }
                    clip = AudioClip.Create("RimlingSfx_" + id, samples.Length, 1, SfxLibrary.SampleRate, false);
                    clip.SetData(samples, 0);
                    sfxCache[id] = clip;
                }
                ApplyVolumes();
                if (sfx.volume > 0.001f) sfx.PlayOneShot(clip);
            }
            catch (Exception e) { VoiceLog.Exception("audio-sfx", "playing sfx '" + id + "' failed", e); }
        }

#if RW17
        float voicePlayStartedAt;
#endif

        // Per frame: follow the playing clip's loudness (for mouth animation) and free finished clips.
        public void Tick(float dt)
        {
            float target = 0f;
            if (voice != null && currentSamples != null)
            {
                if (voice.isPlaying && voice.clip != null)
                {
                    int rate = voice.clip.frequency;
#if RW17
                    // The 1.7 engine's AudioSource has no timeSamples: estimate the playhead from the play start.
                    int frame = (int)((Time.realtimeSinceStartup - voicePlayStartedAt) * rate);
#else
                    int frame = voice.timeSamples;
#endif
                    int window = Math.Max(64, rate / 40);            // ~25 ms
                    int start = (frame - window / 2) * currentChannels;
                    float rms = AudioUtil.Rms(currentSamples, start, window * currentChannels);
                    target = Mathf.Clamp01(Mathf.Pow(rms * 5f, 0.75f));
                }
                else if (!voice.isPlaying)
                {
                    ReleaseCurrent();   // finished: free the clip right away (TTS clips are a few hundred KB each)
                }
            }
            float k = target > level ? 1f - Mathf.Exp(-dt * 30f) : 1f - Mathf.Exp(-dt * 12f);
            level = Mathf.Lerp(level, target, Mathf.Clamp01(k));
            if (level < 0.001f) level = 0f;
        }

        public void Destroy()
        {
            StopVoice();
            foreach (var c in sfxCache.Values) if (c != null) { try { UnityEngine.Object.Destroy(c); } catch { } }
            sfxCache.Clear();
            if (host != null) { try { UnityEngine.Object.Destroy(host); } catch { } }
            host = null; voice = null; sfx = null;
        }
    }
}
