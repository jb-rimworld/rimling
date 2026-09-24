using System;

namespace Rimling.Voice
{
    // Procedurally generated creature sound effects. Pure math (worker-safe); AudioPlayer turns the
    // samples into cached AudioClips once.
    public static class SfxLibrary
    {
        public const int SampleRate = 22050;
        public static readonly string[] Ids = { "click", "squeak", "pop", "yawn", "happy", "scared", "sad", "blip", "snore" };

        // Returns null for unknown ids.
        public static float[] Generate(string id)
        {
            int r = SampleRate;
            float[] b;
            switch ((id ?? "").ToLowerInvariant())
            {
                case "click":
                {
                    b = ToneSynth.Buffer(0.03, r);
                    var s = ToneSynth.Tone(0, 0.018, 2400, 1800, 0.45); s.Attack = 0.0008; s.Decay = 6; s.Release = 0.004;
                    ToneSynth.AddTone(b, r, s);
                    ToneSynth.AddNoise(b, r, 0, 0.01, 0.22, 0.5, 0.0005, 0.006, 11);
                    break;
                }
                case "squeak":
                {
                    b = ToneSynth.Buffer(0.16, r);
                    var s = ToneSynth.Tone(0, 0.14, 720, 1560, 0.42); s.Attack = 0.01; s.Decay = 1.2; s.Harmonic2 = 0.15; s.VibratoHz = 22; s.VibratoDepth = 0.012;
                    ToneSynth.AddTone(b, r, s);
                    break;
                }
                case "pop":
                {
                    b = ToneSynth.Buffer(0.08, r);
                    var s = ToneSynth.Tone(0, 0.07, 950, 260, 0.55); s.Attack = 0.002; s.Decay = 4; s.SineMix = 0.85;
                    ToneSynth.AddTone(b, r, s);
                    break;
                }
                case "yawn":
                {
                    b = ToneSynth.Buffer(1.05, r);
                    var s = ToneSynth.Tone(0, 1.0, 430, 190, 0.36); s.Attack = 0.18; s.Decay = 1.5; s.Release = 0.12; s.SineMix = 0.45; s.Harmonic2 = 0.2; s.VibratoHz = 5; s.VibratoDepth = 0.015;
                    ToneSynth.AddTone(b, r, s);
                    ToneSynth.AddNoise(b, r, 0, 1.0, 0.05, 0.15, 0.2, 0.3, 23);
                    break;
                }
                case "happy":
                {
                    b = ToneSynth.Buffer(0.42, r);
                    double[] notes = { 1046.5, 1318.5, 1568.0 };
                    for (int i = 0; i < notes.Length; i++)
                    {
                        double dur = i == notes.Length - 1 ? 0.2 : 0.11;
                        var s = ToneSynth.Tone(i * 0.09, dur, notes[i], notes[i] * 1.01, 0.34); s.Attack = 0.005; s.Decay = 2.2; s.Harmonic2 = 0.1;
                        ToneSynth.AddTone(b, r, s);
                    }
                    break;
                }
                case "scared":
                {
                    b = ToneSynth.Buffer(0.62, r);
                    var s = ToneSynth.Tone(0, 0.6, 880, 820, 0.36); s.Attack = 0.01; s.Decay = 0.8; s.TremoloHz = 18; s.TremoloDepth = 0.8; s.VibratoHz = 9; s.VibratoDepth = 0.03;
                    ToneSynth.AddTone(b, r, s);
                    break;
                }
                case "sad":
                {
                    b = ToneSynth.Buffer(0.7, r);
                    var a = ToneSynth.Tone(0, 0.24, 523.3, 515, 0.34); a.Attack = 0.02; a.Decay = 1.2;
                    var c = ToneSynth.Tone(0.26, 0.4, 440, 400, 0.32); c.Attack = 0.02; c.Decay = 1.4; c.VibratoHz = 5; c.VibratoDepth = 0.01; c.Release = 0.08;
                    ToneSynth.AddTone(b, r, a);
                    ToneSynth.AddTone(b, r, c);
                    break;
                }
                case "blip":
                {
                    b = ToneSynth.Buffer(0.06, r);
                    var s = ToneSynth.Tone(0, 0.05, 1200, 1250, 0.32); s.Attack = 0.002; s.Decay = 2.5; s.SineMix = 0.3;
                    ToneSynth.AddTone(b, r, s);
                    break;
                }
                case "snore":
                {
                    b = ToneSynth.Buffer(1.45, r);
                    ToneSynth.AddNoise(b, r, 0, 1.4, 0.32, 0.04, 0.55, 0.7, 37);
                    var s = ToneSynth.Tone(0, 1.4, 70, 62, 0.16); s.Attack = 0.55; s.Decay = 0; s.Release = 0.7; s.SineMix = 0.5; s.TremoloHz = 28; s.TremoloDepth = 0.6;
                    ToneSynth.AddTone(b, r, s);
                    break;
                }
                default:
                    return null;
            }
            ToneSynth.SoftClip(b);
            return b;
        }
    }
}
