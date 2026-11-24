using System;
using Rimling.Core;
using UnityEngine;

namespace Rimling.Voice
{
#if RW17
    // RimWorld 1.7 runs on the new Waylith engine, which has no UnityEngine.Microphone. Voice input is therefore
    // unavailable there: Devices stays empty, Start() reports "no microphone" and the player keeps text input.
    public sealed class MicRecorder
    {
        public const int TargetRate = 16000;
        public const int BufferSeconds = 30;
        public bool Recording => false;
        public float Elapsed => 0f;
        public static string[] Devices => new string[0];
        public bool Start(string preferredDevice, out string error) { error = "no microphone"; return false; }
        public float[] StopAndRead(out int sampleRate, out int channels) { sampleRate = TargetRate; channels = 1; return new float[0]; }
        public void Abort() { }
    }
#else
    // Thin wrapper around UnityEngine.Microphone. MAIN THREAD ONLY.
    //
    // Platform notes (in-game spike 24.09.2026, Unity 2022.3.35f1):
    //  - macOS: Microphone.devices lists devices and Start() returns a clip, but RimWorldMac.app has no
    //    NSMicrophoneUsageDescription, so TCC silently delivers zeros and GetPosition stays 0. No crash, no
    //    permission dialog. We detect "only zeros" and switch the player to text input.
    //  - Windows: works; Windows privacy settings ("let desktop apps access your microphone") can also lead to
    //    silence, which the same check catches.
    //  - Never started automatically: only after the player's explicit consent (settings.micConsentGiven).
    public sealed class MicRecorder
    {
        public const int TargetRate = 16000;
        public const int BufferSeconds = 30;

        string device;
        AudioClip clip;
        float startedAt;
        bool ended;

        public bool Recording { get; private set; }
        public float Elapsed => Recording ? Time.realtimeSinceStartup - startedAt : 0f;

        static string[] cachedDevices = new string[0];
        static float devicesAt = -100f;

        // Cached for 2 s (Microphone.devices allocates on every call).
        public static string[] Devices
        {
            get
            {
                if (!RimlingMainThread.IsMainThread) return cachedDevices;   // Unity API: main thread only
                float now = Time.realtimeSinceStartup;
                if (now - devicesAt > 2f || now < devicesAt)
                {
                    devicesAt = now;
                    try { cachedDevices = Microphone.devices ?? new string[0]; }
                    catch (Exception e) { cachedDevices = new string[0]; VoiceLog.Exception("mic-devices", "listing microphones", e); }
                }
                return cachedDevices;
            }
        }

        public bool Start(string preferredDevice, out string error)
        {
            error = null;
            if (Recording) return true;
            try
            {
                var devices = Devices;
                if (devices.Length == 0) { error = "no microphone"; return false; }
                device = null;   // null = system default
                if (!string.IsNullOrEmpty(preferredDevice))
                    foreach (var d in devices) if (d == preferredDevice) { device = d; break; }

                int rate = TargetRate;
                try
                {
                    Microphone.GetDeviceCaps(device, out int min, out int max);
                    if (min > 0 || max > 0)
                    {
                        if (max > 0 && rate > max) rate = max;
                        if (min > 0 && rate < min) rate = min;
                    }
                }
                catch { }
                clip = Microphone.Start(device, true, BufferSeconds, rate);
                if (clip == null) { error = "Microphone.Start returned nothing"; return false; }
                startedAt = Time.realtimeSinceStartup;
                ended = false;
                Recording = true;
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                SafeEnd();
                return false;
            }
        }

        // Stops and returns everything recorded so far (interleaved). Empty array when nothing arrived.
        public float[] StopAndRead(out int sampleRate, out int channels)
        {
            sampleRate = TargetRate; channels = 1;
            if (!Recording) return new float[0];
            float[] data = new float[0];
            try
            {
                int pos = Microphone.GetPosition(device);        // read BEFORE End(), afterwards it is 0
                Microphone.End(device);
                ended = true;
                if (clip != null)
                {
                    sampleRate = clip.frequency;
                    channels = Math.Max(1, clip.channels);
                    int frames = Math.Min(pos, clip.samples);
                    if (frames > 0)
                    {
                        data = new float[frames * channels];
                        clip.GetData(data, 0);
                    }
                }
            }
            catch (Exception e) { VoiceLog.Exception("mic-read", "reading microphone", e); }
            finally { SafeEnd(); }
            return data;
        }

        public void Abort() => SafeEnd();

        void SafeEnd()
        {
            if (Recording && !ended) { try { Microphone.End(device); } catch { } }
            ended = false;
            if (clip != null) { try { UnityEngine.Object.Destroy(clip); } catch { } }
            clip = null;
            Recording = false;
        }
    }
#endif
}
