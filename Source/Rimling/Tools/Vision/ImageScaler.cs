using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Rimling.Core;

namespace Rimling.Tools.Vision
{
    // Pixel work for screenshots, meant for WORKER threads: box-filter downscaling and image encoding
    // (ImageConversion.EncodeArrayToJPG/PNG are thread-safe in Unity 2022; if one still refuses, the encoding is
    // repeated on the main thread through a temporary Texture2D).
    // All pixel buffers keep Unity's row order (bottom row first), which is what the encoders expect.
    public static class ImageScaler
    {
        // Largest size that fits into maxSide x maxSide without upscaling, aspect kept.
        public static void FitInto(int w, int h, int maxSide, out int dw, out int dh)
        {
            if (w <= 0 || h <= 0) { dw = dh = 0; return; }
            double scale = Math.Min(1.0, Math.Min(maxSide / (double)w, maxSide / (double)h));
            dw = Math.Max(1, (int)Math.Round(w * scale));
            dh = Math.Max(1, (int)Math.Round(h * scale));
            if (dw > w) dw = w;
            if (dh > h) dh = h;
        }

        // Area average (every source pixel counts once). dw <= sw and dh <= sh. Returns RGBA bytes, alpha 255.
        public static byte[] Downscale(Color32[] src, int sw, int sh, int dw, int dh)
        {
            if (src == null || src.Length < sw * sh) throw new ArgumentException("pixel buffer too small");
            if (dw >= sw && dh >= sh) return ToBytes(src, sw, sh);
            dw = Math.Min(dw, sw);
            dh = Math.Min(dh, sh);
            var dst = new byte[dw * dh * 4];
            var colOf = new int[sw];
            var colCount = new int[dw];
            for (int x = 0; x < sw; x++)
            {
                int d = (int)((long)x * dw / sw);
                colOf[x] = d;
                colCount[d]++;
            }
            var sr = new int[dw];
            var sg = new int[dw];
            var sb = new int[dw];
            for (int y = 0; y < dh; y++)
            {
                int y0 = (int)((long)y * sh / dh), y1 = (int)((long)(y + 1) * sh / dh);
                if (y1 <= y0) y1 = y0 + 1;
                Array.Clear(sr, 0, dw);
                Array.Clear(sg, 0, dw);
                Array.Clear(sb, 0, dw);
                for (int yy = y0; yy < y1 && yy < sh; yy++)
                {
                    int row = yy * sw;
                    for (int x = 0; x < sw; x++)
                    {
                        var c = src[row + x];
                        int d = colOf[x];
                        sr[d] += c.r;
                        sg[d] += c.g;
                        sb[d] += c.b;
                    }
                }
                int rows = Math.Min(y1, sh) - y0;
                int o = y * dw * 4;
                for (int x = 0; x < dw; x++)
                {
                    int n = Math.Max(1, colCount[x] * rows);
                    dst[o++] = (byte)((sr[x] + n / 2) / n);
                    dst[o++] = (byte)((sg[x] + n / 2) / n);
                    dst[o++] = (byte)((sb[x] + n / 2) / n);
                    dst[o++] = 255;
                }
            }
            return dst;
        }

        public static byte[] ToBytes(Color32[] src, int w, int h)
        {
            var dst = new byte[w * h * 4];
            int o = 0;
            for (int i = 0; i < w * h; i++)
            {
                var c = src[i];
                dst[o++] = c.r;
                dst[o++] = c.g;
                dst[o++] = c.b;
                dst[o++] = 255;
            }
            return dst;
        }

        public static byte[] EncodeJpg(byte[] rgba, int w, int h, int quality)
        {
            quality = Math.Max(1, Math.Min(100, quality));
            try
            {
                var jpg = ImageConversion.EncodeArrayToJPG(rgba, GraphicsFormat.R8G8B8A8_UNorm, (uint)w, (uint)h, (uint)(w * 4), quality);
                if (jpg != null && jpg.Length > 0) return jpg;
            }
            catch (Exception e) { RLog.Debug("JPG encoding off the main thread failed (" + e.Message + "); encoding on the main thread"); }
            return RimlingMainThread.Run(() => EncodeOnMain(rgba, w, h, false, quality), 15000);
        }

        public static byte[] EncodePng(byte[] rgba, int w, int h)
        {
            try
            {
                var png = ImageConversion.EncodeArrayToPNG(rgba, GraphicsFormat.R8G8B8A8_UNorm, (uint)w, (uint)h, (uint)(w * 4));
                if (png != null && png.Length > 0) return png;
            }
            catch (Exception e) { RLog.Debug("PNG encoding off the main thread failed (" + e.Message + "); encoding on the main thread"); }
            return RimlingMainThread.Run(() => EncodeOnMain(rgba, w, h, true, 0), 30000);
        }

        // MAIN THREAD fallback.
        static byte[] EncodeOnMain(byte[] rgba, int w, int h, bool png, int quality)
        {
            Texture2D tex = null;
            try
            {
                tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
                tex.LoadRawTextureData(rgba);
                return png ? tex.EncodeToPNG() : tex.EncodeToJPG(quality);
            }
            finally { if (tex != null) UnityEngine.Object.Destroy(tex); }
        }
    }
}
