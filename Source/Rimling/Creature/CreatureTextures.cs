using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // Shared textures: emote icons, the ground shadow and two small procedural textures
    // (a rounded panel for bubbles/chips and an ellipse ring for the listening indicator).
    // Everything is created lazily on the main thread.
    [StaticConstructorOnStartup]   // Texture2D fields: RimWorld warns at startup without it (textures are still created lazily)
    internal static class CreatureTextures
    {
        public static readonly string[] KnownEmotes = { "heart", "exclaim", "question", "zzz", "sweat", "tear", "gear", "note", "sparkle" };

        static readonly Dictionary<string, Texture2D> emotes = new Dictionary<string, Texture2D>();
        static Texture2D shadow, rounded, ring;
        static bool shadowTried, shadowFromMod;

        public static Texture2D Emote(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (emotes.TryGetValue(id, out var t)) return t;
            t = null;
            // ids are simple words; never let a caller walk the texture tree
            if (id.IndexOf('/') < 0 && id.IndexOf('\\') < 0 && id.IndexOf('.') < 0)
            {
                try { t = ContentFinder<Texture2D>.Get("Rimling/Emotes/" + id, false); } catch { t = null; }
            }
            if (t == null) CreatureLog.Warn("emote-" + id, "unknown emote '" + id + "'.");
            emotes[id] = t;
            return t;
        }

        public static Texture2D Shadow
        {
            get
            {
                if (!shadowTried)
                {
                    shadowTried = true;
                    try { shadow = ContentFinder<Texture2D>.Get("Rimling/UI/shadow", false); } catch { shadow = null; }
                    shadowFromMod = shadow != null;
                    if (shadow == null) shadow = MakeEllipse(128, 64);
                }
                return shadow;
            }
        }

        // A def/language reload destroys every texture the mod loaded (ModContentHolder.ClearDestroy), so the
        // cached emote icons and a loaded shadow must be fetched again. The procedural textures are ours and survive.
        public static void DropLoadedTextures()
        {
            emotes.Clear();
            if (shadowFromMod)
            {
                shadow = null;
                shadowTried = false;
                shadowFromMod = false;
            }
        }

        // 64x64 white rounded rectangle (radius 14) for Widgets.DrawAtlas (corner size = width/4).
        public static Texture2D Rounded => rounded ?? (rounded = MakeRounded(64, 14f));

        public static Texture2D Ring => ring ?? (ring = MakeRing(128, 64));

        static Texture2D NewTex(int w, int h)
        {
            return new Texture2D(w, h, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.DontSave,
                name = "RimlingProcedural"
            };
        }

        static Texture2D MakeRounded(int size, float radius)
        {
            var t = NewTex(size, size);
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float fx = x + 0.5f, fy = y + 0.5f;
                    float cx = Mathf.Clamp(fx, radius, size - radius);
                    float cy = Mathf.Clamp(fy, radius, size - radius);
                    float d = Mathf.Sqrt((fx - cx) * (fx - cx) + (fy - cy) * (fy - cy));
                    float a = Mathf.Clamp01(radius - d + 0.5f);
                    px[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255f));
                }
            t.SetPixels32(px);
            t.Apply(false, true);
            return t;
        }

        static Texture2D MakeRing(int w, int h)
        {
            var t = NewTex(w, h);
            var px = new Color32[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float u = (x + 0.5f - w * 0.5f) / (w * 0.5f);
                    float v = (y + 0.5f - h * 0.5f) / (h * 0.5f);
                    float r = Mathf.Sqrt(u * u + v * v);
                    float band = Mathf.Exp(-((r - 0.82f) * (r - 0.82f)) / (2f * 0.07f * 0.07f));
                    float fill = r < 0.82f ? 0.18f * (r / 0.82f) : 0f;
                    float a = Mathf.Clamp01(band + fill);
                    if (r > 1f) a = 0f;
                    px[y * w + x] = new Color32(255, 255, 255, (byte)(a * 255f));
                }
            t.SetPixels32(px);
            t.Apply(false, true);
            return t;
        }

        static Texture2D MakeEllipse(int w, int h)
        {
            var t = NewTex(w, h);
            var px = new Color32[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float u = (x + 0.5f - w * 0.5f) / (w * 0.5f);
                    float v = (y + 0.5f - h * 0.5f) / (h * 0.5f);
                    float r = Mathf.Sqrt(u * u + v * v);
                    float a = Mathf.Clamp01(1f - r) * 0.7f;
                    px[y * w + x] = new Color32(0, 0, 0, (byte)(a * 255f));
                }
            t.SetPixels32(px);
            t.Apply(false, true);
            return t;
        }
    }
}
