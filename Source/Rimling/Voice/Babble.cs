using System;
using System.Collections.Generic;

namespace Rimling.Voice
{
    // Procedural "animalese": one short chirpy tone per letter (a syllable every ~75 ms), pitch shaped by the
    // letter (vowels sing, consonants click), silence on spaces and punctuation, rising intonation on questions.
    // Pure math (worker-safe); the AudioClip is created by AudioPlayer on the main thread.
    public static class Babble
    {
        public const int SampleRate = 22050;
        public const double MaxSeconds = 6.0;
        public const double BaseHz = 330.0;
        const double SyllableGap = 0.075;
        const int MaxSyllables = 72;

        struct Syl { public double Start, Dur, Freq, Amp; }

        // Returns mono samples at SampleRate. pitchMul = skin babblePitch (1 = default).
        public static float[] Synthesize(string text, float pitchMul, int seed)
        {
            if (string.IsNullOrEmpty(text)) return new float[0];
            if (pitchMul <= 0.05f || float.IsNaN(pitchMul)) pitchMul = 1f;
            var rng = new Random(seed);

            // Sub-sample letters when the text is long so the whole reply fits into MaxSeconds.
            int letters = 0;
            foreach (char ch in text) if (char.IsLetterOrDigit(ch)) letters++;
            int keepEvery = Math.Max(1, (int)Math.Ceiling(letters / (double)MaxSyllables));

            var syls = new List<Syl>(Math.Min(letters, MaxSyllables) + 4);
            double t = 0.02;
            int letterIndex = 0;
            int sentenceStart = 0;
            bool lastWasSpace = false;
            foreach (char raw in text)
            {
                if (t >= MaxSeconds - 0.12) break;
                char c = char.ToLowerInvariant(raw);
                if (char.IsLetterOrDigit(c))
                {
                    lastWasSpace = false;
                    if (letterIndex++ % keepEvery != 0) continue;
                    double dur = 0.060 + rng.NextDouble() * 0.050 + (IsVowel(c) ? 0.010 : 0.0);
                    double freq = BaseHz * pitchMul * LetterFactor(c) * (1.0 + (rng.NextDouble() - 0.5) * 0.08);
                    double amp = IsVowel(c) ? 0.42 : 0.33;
                    syls.Add(new Syl { Start = t, Dur = dur, Freq = freq, Amp = amp });
                    t += SyllableGap + (rng.NextDouble() - 0.5) * 0.016;
                    continue;
                }
                if (char.IsWhiteSpace(c))
                {
                    if (!lastWasSpace) t += keepEvery > 1 ? 0.025 : 0.045;
                    lastWasSpace = true;
                    continue;
                }
                lastWasSpace = false;
                switch (c)
                {
                    case ',': case ';': case ':': case '-': case '–':
                        t += keepEvery > 1 ? 0.08 : 0.14;
                        break;
                    case '?':
                        Intonate(syls, sentenceStart, rising: true, loud: false);
                        sentenceStart = syls.Count; t += 0.22;
                        break;
                    case '!':
                        Intonate(syls, sentenceStart, rising: false, loud: true);
                        sentenceStart = syls.Count; t += 0.2;
                        break;
                    case '.': case '…':
                        Intonate(syls, sentenceStart, rising: false, loud: false);
                        sentenceStart = syls.Count; t += 0.2;
                        break;
                }
            }
            if (syls.Count == 0) return new float[0];

            var last = syls[syls.Count - 1];
            double total = Math.Min(MaxSeconds, last.Start + last.Dur + 0.06);
            var buf = ToneSynth.Buffer(total, SampleRate);
            foreach (var s in syls)
            {
                var spec = ToneSynth.Tone(s.Start, s.Dur, s.Freq * 1.04, s.Freq * 0.96, s.Amp);
                spec.Attack = 0.006;
                spec.Decay = 2.2;
                spec.Release = 0.008;
                spec.SineMix = 0.62;
                spec.Harmonic2 = 0.12;
                ToneSynth.AddTone(buf, SampleRate, spec);
            }
            ToneSynth.SoftClip(buf);
            return buf;
        }

        // Questions rise at the end, statements fall slightly, exclamations get louder and a touch higher.
        static void Intonate(List<Syl> syls, int from, bool rising, bool loud)
        {
            int n = syls.Count - from;
            if (n <= 0) return;
            int tail = Math.Min(4, n);
            for (int k = 0; k < tail; k++)
            {
                int idx = syls.Count - tail + k;
                var s = syls[idx];
                double pos = (k + 1) / (double)tail;
                if (rising) s.Freq *= 1.0 + 0.28 * pos;
                else if (!loud) s.Freq *= 1.0 - 0.07 * pos;
                syls[idx] = s;
            }
            if (loud)
                for (int idx = from; idx < syls.Count; idx++) { var s = syls[idx]; s.Amp *= 1.15; s.Freq *= 1.05; syls[idx] = s; }
        }

        static bool IsVowel(char c) => "aeiouyäöüáàâéèêíìîóòôúùûåæø".IndexOf(c) >= 0;

        static double LetterFactor(char c)
        {
            switch (c)
            {
                case 'a': case 'á': case 'à': case 'â': case 'å': return 1.00;
                case 'e': case 'é': case 'è': case 'ê': return 1.12;
                case 'i': case 'í': case 'ì': case 'î': return 1.26;
                case 'o': case 'ó': case 'ò': case 'ô': case 'ø': return 0.90;
                case 'u': case 'ú': case 'ù': case 'û': return 0.84;
                case 'y': return 1.18;
                case 'ä': case 'æ': return 1.06;
                case 'ö': return 0.95;
                case 'ü': return 1.22;
            }
            if (char.IsDigit(c)) return 1.02 + (c - '0') * 0.012;
            return 0.94 + ((c * 7) % 9) * 0.02;   // consonants: 0.94 … 1.10, stable per letter
        }
    }
}
