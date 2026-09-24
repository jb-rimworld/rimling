using System;

namespace Rimling.Voice
{
    // Tiny additive synthesizer shared by Babble and the SFX library. Pure math (worker-safe).
    // All times in seconds; buffers are mono float samples.
    public static class ToneSynth
    {
        public struct ToneSpec
        {
            public double Start, Duration;
            public double FreqStart, FreqEnd;       // linear glide
            public double Amp;
            public double Attack;                   // linear rise time
            public double Decay;                    // exponential decay strength over the body (0 = sustain)
            public double Release;                  // linear fade at the end (anti-click, min 4 ms)
            public double SineMix;                  // 1 = pure sine, 0 = pure triangle
            public double Harmonic2;                // amount of 2nd harmonic
            public double TremoloHz, TremoloDepth;  // amplitude modulation
            public double VibratoHz, VibratoDepth;  // frequency modulation (fraction of freq)
        }

        public static ToneSpec Tone(double start, double dur, double f0, double f1, double amp)
        {
            return new ToneSpec { Start = start, Duration = dur, FreqStart = f0, FreqEnd = f1, Amp = amp, Attack = 0.006, Decay = 2.5, Release = 0.006, SineMix = 0.65 };
        }

        public static float[] Buffer(double seconds, int rate) => new float[Math.Max(1, (int)Math.Ceiling(seconds * rate))];

        // Envelope in [0,1] at time t within a note of length dur.
        static double Envelope(double t, double dur, double attack, double decay, double release)
        {
            if (t < 0 || t >= dur) return 0;
            double a = Math.Max(0.0005, Math.Min(attack, dur * 0.9));
            double env = t < a ? t / a : Math.Exp(-decay * (t - a) / Math.Max(1e-4, dur - a));
            double r = Math.Max(0.004, Math.Min(release, dur * 0.5));
            if (t > dur - r) env *= (dur - t) / r;
            return env;
        }

        public static void AddTone(float[] buf, int rate, ToneSpec s)
        {
            if (buf == null || s.Duration <= 0) return;
            int i0 = (int)(s.Start * rate);
            int n = (int)(s.Duration * rate);
            double phase = 0;
            for (int k = 0; k < n; k++)
            {
                int idx = i0 + k;
                if (idx < 0) continue;
                if (idx >= buf.Length) break;
                double t = (double)k / rate;
                double u = t / s.Duration;
                double f = s.FreqStart + (s.FreqEnd - s.FreqStart) * u;
                if (s.VibratoDepth > 0) f *= 1 + s.VibratoDepth * Math.Sin(2 * Math.PI * s.VibratoHz * t);
                phase += f / rate;
                phase -= Math.Floor(phase);
                double sine = Math.Sin(2 * Math.PI * phase);
                double tri = 1 - 4 * Math.Abs(phase - 0.5);
                double w = s.SineMix * sine + (1 - s.SineMix) * tri;
                if (s.Harmonic2 > 0) w += s.Harmonic2 * Math.Sin(4 * Math.PI * phase);
                double env = Envelope(t, s.Duration, s.Attack, s.Decay, s.Release);
                if (s.TremoloDepth > 0) env *= 1 - s.TremoloDepth * (0.5 + 0.5 * Math.Sin(2 * Math.PI * s.TremoloHz * t));
                buf[idx] += (float)(w * env * s.Amp);
            }
        }

        // Low-passed noise (one-pole filter, smoothing 0..1: lower = darker) with attack/release swell.
        public static void AddNoise(float[] buf, int rate, double start, double dur, double amp, double smoothing, double attack, double release, int seed)
        {
            if (buf == null || dur <= 0) return;
            var rng = new Random(seed);
            int i0 = (int)(start * rate);
            int n = (int)(dur * rate);
            double y = 0;
            double gain = 1.0 / Math.Max(0.02, Math.Sqrt(smoothing));   // keep loudness roughly stable across filter settings
            for (int k = 0; k < n; k++)
            {
                int idx = i0 + k;
                if (idx < 0) continue;
                if (idx >= buf.Length) break;
                double t = (double)k / rate;
                double x = rng.NextDouble() * 2 - 1;
                y += smoothing * (x - y);
                double env = Envelope(t, dur, attack, 0, release);
                buf[idx] += (float)(y * gain * env * amp);
            }
        }

        // Gentle saturation so overlapping notes never hard-clip (only applied when something is actually hot).
        public static void SoftClip(float[] buf)
        {
            if (buf == null) return;
            float peak = 0f;
            for (int i = 0; i < buf.Length; i++) { float a = Math.Abs(buf[i]); if (a > peak) peak = a; }
            if (peak <= 0.95f) return;
            for (int i = 0; i < buf.Length; i++) buf[i] = (float)Math.Tanh(buf[i]);
        }
    }
}
