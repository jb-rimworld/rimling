using System;
using System.IO;
using System.Text;

namespace Rimling.Voice
{
    // Pure sample/format helpers (no Unity calls → safe on worker threads).
    // Samples are float in [-1, 1], interleaved when channels > 1.
    public static class AudioUtil
    {
        // ---------- PCM16 <-> float ----------

        public static float[] Pcm16ToFloat(byte[] data, int offset, int byteCount)
        {
            if (data == null) return new float[0];
            byteCount = Math.Max(0, Math.Min(byteCount, data.Length - offset));
            int n = byteCount / 2;
            var res = new float[n];
            for (int i = 0; i < n; i++)
            {
                short s = (short)(data[offset + i * 2] | (data[offset + i * 2 + 1] << 8));
                res[i] = s / 32768f;
            }
            return res;
        }

        public static byte[] FloatToPcm16(float[] samples)
        {
            if (samples == null) return new byte[0];
            var res = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
            {
                float f = samples[i];
                if (f > 1f) f = 1f; else if (f < -1f) f = -1f;
                short s = (short)Math.Round(f * 32767f);
                res[i * 2] = (byte)(s & 0xFF);
                res[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }
            return res;
        }

        // ---------- WAV (RIFF) ----------

        public static bool LooksLikeWav(byte[] b)
        {
            return b != null && b.Length >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'A' && b[10] == 'V' && b[11] == 'E';
        }

        // Standard 44-byte-header 16-bit PCM WAV.
        public static byte[] EncodeWav(float[] samples, int sampleRate, int channels)
        {
            var pcm = FloatToPcm16(samples);
            using (var ms = new MemoryStream(44 + pcm.Length))
            using (var w = new BinaryWriter(ms))
            {
                w.Write(Encoding.ASCII.GetBytes("RIFF"));
                w.Write(36 + pcm.Length);
                w.Write(Encoding.ASCII.GetBytes("WAVE"));
                w.Write(Encoding.ASCII.GetBytes("fmt "));
                w.Write(16);
                w.Write((short)1);                           // PCM
                w.Write((short)channels);
                w.Write(sampleRate);
                w.Write(sampleRate * channels * 2);          // byte rate
                w.Write((short)(channels * 2));              // block align
                w.Write((short)16);                          // bits per sample
                w.Write(Encoding.ASCII.GetBytes("data"));
                w.Write(pcm.Length);
                w.Write(pcm);
                w.Flush();
                return ms.ToArray();
            }
        }

        // Robust RIFF parser: walks chunks (macOS `say` writes a JUNK chunk before "fmt "), supports
        // 8/16/24/32-bit integer PCM, 32-bit float, and WAVE_FORMAT_EXTENSIBLE.
        public static bool TryDecodeWav(byte[] wav, out float[] samples, out int sampleRate, out int channels, out string error)
        {
            samples = null; sampleRate = 0; channels = 0; error = null;
            if (!LooksLikeWav(wav)) { error = "not a RIFF/WAVE file"; return false; }
            int format = 0, bits = 0, dataOff = -1, dataLen = 0;
            int pos = 12;
            while (pos + 8 <= wav.Length)
            {
                string id = Encoding.ASCII.GetString(wav, pos, 4);
                long size = (uint)BitConverter.ToInt32(wav, pos + 4);
                int body = pos + 8;
                if (id == "fmt " && body + 16 <= wav.Length)
                {
                    format = BitConverter.ToUInt16(wav, body);
                    channels = BitConverter.ToUInt16(wav, body + 2);
                    sampleRate = BitConverter.ToInt32(wav, body + 4);
                    bits = BitConverter.ToUInt16(wav, body + 14);
                    if (format == 0xFFFE)
                    {
                        // WAVE_FORMAT_EXTENSIBLE: the sub-format GUID starts at body+24; its first two bytes are the real format tag
                        format = body + 26 <= wav.Length ? BitConverter.ToUInt16(wav, body + 24) : 1;
                    }
                }
                else if (id == "data")
                {
                    dataOff = body;
                    long remaining = wav.Length - body;
                    dataLen = (int)(size == 0 || size == 0xFFFFFFFF || size > remaining ? remaining : size);
                    break;
                }
                long next = body + size + (size & 1);
                if (next <= pos || next > int.MaxValue) break;
                pos = (int)next;
            }
            if (dataOff < 0) { error = "no data chunk"; return false; }
            if (channels <= 0 || sampleRate <= 0) { error = "missing format chunk"; return false; }
            if (format == 1)
            {
                switch (bits)
                {
                    case 16: samples = Pcm16ToFloat(wav, dataOff, dataLen); break;
                    case 8:
                        samples = new float[dataLen];
                        for (int i = 0; i < dataLen; i++) samples[i] = (wav[dataOff + i] - 128) / 128f;
                        break;
                    case 24:
                    {
                        int n = dataLen / 3;
                        samples = new float[n];
                        for (int i = 0; i < n; i++)
                        {
                            int o = dataOff + i * 3;
                            int v = (wav[o] << 8) | (wav[o + 1] << 16) | (wav[o + 2] << 24);
                            samples[i] = (v >> 8) / 8388608f;
                        }
                        break;
                    }
                    case 32:
                    {
                        int n = dataLen / 4;
                        samples = new float[n];
                        for (int i = 0; i < n; i++) samples[i] = BitConverter.ToInt32(wav, dataOff + i * 4) / 2147483648f;
                        break;
                    }
                    default: error = "unsupported bit depth " + bits; return false;
                }
            }
            else if (format == 3 && bits == 32)
            {
                int n = dataLen / 4;
                samples = new float[n];
                for (int i = 0; i < n; i++) samples[i] = BitConverter.ToSingle(wav, dataOff + i * 4);
            }
            else { error = "unsupported WAV encoding " + format; return false; }
            // drop a trailing partial frame
            int whole = samples.Length - samples.Length % channels;
            if (whole != samples.Length) Array.Resize(ref samples, whole);
            return true;
        }

        // ---------- processing ----------

        public static float[] DownmixToMono(float[] interleaved, int channels)
        {
            if (interleaved == null) return new float[0];
            if (channels <= 1) return interleaved;
            int frames = interleaved.Length / channels;
            var res = new float[frames];
            for (int f = 0; f < frames; f++)
            {
                float sum = 0f;
                for (int c = 0; c < channels; c++) sum += interleaved[f * channels + c];
                res[f] = sum / channels;
            }
            return res;
        }

        // Linear-interpolation resampler (mono). Good enough for speech → 16 kHz STT uploads.
        public static float[] Resample(float[] mono, int fromRate, int toRate)
        {
            if (mono == null || mono.Length == 0 || fromRate <= 0 || toRate <= 0 || fromRate == toRate) return mono ?? new float[0];
            int outLen = (int)((long)mono.Length * toRate / fromRate);
            var res = new float[outLen];
            double step = (double)fromRate / toRate;
            for (int i = 0; i < outLen; i++)
            {
                double src = i * step;
                int i0 = (int)src;
                int i1 = Math.Min(i0 + 1, mono.Length - 1);
                double t = src - i0;
                res[i] = (float)(mono[i0] * (1 - t) + mono[i1] * t);
            }
            return res;
        }

        public static float Rms(float[] s, int start, int count)
        {
            if (s == null || s.Length == 0) return 0f;
            if (start < 0) { count += start; start = 0; }
            int end = Math.Min(s.Length, start + count);
            if (end <= start) return 0f;
            double sum = 0;
            for (int i = start; i < end; i++) sum += s[i] * s[i];
            return (float)Math.Sqrt(sum / (end - start));
        }

        public static float Peak(float[] s)
        {
            float p = 0f;
            if (s == null) return p;
            for (int i = 0; i < s.Length; i++) { float a = Math.Abs(s[i]); if (a > p) p = a; }
            return p;
        }

        // True when nothing but exact digital silence arrived (the macOS TCC symptom: the mic "records" zeros).
        public static bool IsAllZero(float[] s)
        {
            if (s == null) return true;
            for (int i = 0; i < s.Length; i++) if (s[i] > 1e-7f || s[i] < -1e-7f) return false;
            return true;
        }

        // Cuts leading/trailing silence using 20 ms frame RMS. Returns null when no frame is above the threshold.
        // The threshold adapts to the noise floor so a noisy room does not count as speech.
        public static float[] TrimSilence(float[] mono, int rate, float minThreshold, float padSeconds)
        {
            if (mono == null || mono.Length == 0 || rate <= 0) return null;
            int frame = Math.Max(1, rate / 50);
            int frames = mono.Length / frame;
            if (frames == 0) return null;
            var rms = new float[frames];
            for (int f = 0; f < frames; f++) rms[f] = Rms(mono, f * frame, frame);
            var sorted = (float[])rms.Clone();
            Array.Sort(sorted);
            float noiseFloor = sorted[Math.Min(sorted.Length - 1, sorted.Length / 10)];
            float peak = sorted[sorted.Length - 1];
            float threshold = Math.Max(minThreshold, Math.Max(noiseFloor * 2.5f, peak * 0.08f));
            int first = -1, last = -1;
            for (int f = 0; f < frames; f++) if (rms[f] >= threshold) { if (first < 0) first = f; last = f; }
            if (first < 0) return null;
            int pad = (int)(padSeconds * rate);
            int start = Math.Max(0, first * frame - pad);
            int end = Math.Min(mono.Length, (last + 1) * frame + pad);
            var res = new float[end - start];
            Array.Copy(mono, start, res, 0, res.Length);
            return res;
        }

        // Scales quiet recordings up (never down) so the peak reaches targetPeak, limited to maxGain.
        public static void Normalize(float[] s, float targetPeak, float maxGain)
        {
            float peak = Peak(s);
            if (peak <= 1e-5f) return;
            float gain = Math.Min(maxGain, targetPeak / peak);
            if (gain <= 1.01f) return;
            for (int i = 0; i < s.Length; i++) s[i] *= gain;
        }
    }
}
