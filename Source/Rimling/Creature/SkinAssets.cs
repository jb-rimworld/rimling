using System;
using System.Collections.Generic;
using System.IO;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // Textures of one CompanionSkinDef plus the measured opaque body bounds (used for tight hit
    // testing and a tight window rect). Cached per def. MAIN THREAD only.
    public sealed class SkinAssets
    {
        public CompanionSkinDef Def;
        public Texture2D Front, FrontGlow, FrontBlink, FrontTalk, Side, SideGlow, SideBlink;
        // Optional side walk cycle: <texPath>/side_walk_0 .. side_walk_N (+ side_walk_N_glow), same 256 canvas as
        // side.png. Used only while walking; null when the skin has fewer than 2 frames (then: side + bob).
        public Texture2D[] Walk, WalkGlow;
        public int WalkFrameCount => Walk != null ? Walk.Length : 0;
        public const int MaxWalkFrames = 8;
        public Rect BodyN = new Rect(0.08f, 0.04f, 0.84f, 0.93f);   // fallback when the PNGs cannot be measured
        public float FootN = 0.97f;
        public bool Valid => Front != null;
        // The front texture was loaded but Unity has destroyed it since (a def/language reload runs
        // ModContentHolder.ClearDestroy on every mod texture). The whole set must be loaded again.
        public bool Destroyed => (object)Front != null && Front == null;

        static readonly Dictionary<string, SkinAssets> cache = new Dictionary<string, SkinAssets>();

        public static SkinAssets Get(CompanionSkinDef def)
        {
            if (def == null) return null;
            if (cache.TryGetValue(def.defName, out var a)) return a;
            a = Load(def);
            cache[def.defName] = a;
            return a;
        }

        public static void Invalidate(string defName)
        {
            if (defName != null) cache.Remove(defName);
        }

        // After a def/language reload: the cached sets point to destroyed textures and old def objects.
        public static void ClearAll() => cache.Clear();

        static SkinAssets Load(CompanionSkinDef def)
        {
            var a = new SkinAssets { Def = def };
            string p = (def.texPath ?? "").Trim().TrimEnd('/');
            if (p.Length == 0)
            {
                CreatureLog.Warn("nopath-" + def.defName, "skin " + def.defName + " has no texPath.");
                return a;
            }
            a.Front = Tex(p + "/front");
            a.FrontGlow = Tex(p + "/front_glow");
            a.FrontBlink = Tex(p + "/front_blink");
            a.FrontTalk = Tex(p + "/front_talk");
            a.Side = Tex(p + "/side");
            a.SideGlow = Tex(p + "/side_glow");
            a.SideBlink = Tex(p + "/side_blink");
            if (a.Side == null)
            {
                // A skin without a side view simply walks facing front.
                a.Side = a.Front; a.SideGlow = a.FrontGlow; a.SideBlink = a.FrontBlink;
            }
            a.LoadWalkFrames(p);
            if (a.Front == null)
            {
                CreatureLog.Warn("notex-" + def.defName, "skin " + def.defName + " has no texture at Textures/" + p + "/front.png.");
                return a;
            }
            try { a.MeasureBounds(def, p); }
            catch (Exception e) { CreatureLog.Error("skin bounds " + def.defName, e); }
            return a;
        }

        void LoadWalkFrames(string p)
        {
            var frames = new List<Texture2D>(4);
            var glows = new List<Texture2D>(4);
            for (int i = 0; i < MaxWalkFrames; i++)
            {
                var t = Tex(p + "/side_walk_" + i);
                if (t == null) break;
                frames.Add(t);
                glows.Add(Tex(p + "/side_walk_" + i + "_glow") ?? SideGlow);
            }
            if (frames.Count < 2) return;
            Walk = frames.ToArray();
            WalkGlow = glows.ToArray();
        }

        static Texture2D Tex(string path)
        {
            try { return ContentFinder<Texture2D>.Get(path, false); }
            catch { return null; }
        }

        // Reads the source PNGs once (the loaded textures are GPU-only / not readable) and computes the
        // bounding box of opaque pixels of the front and side views.
        void MeasureBounds(CompanionSkinDef def, string texPath)
        {
            bool any = false;
            int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
            float foot = -1f;
            // front + side + walk frames: the window clips drawing to its rect, so every view must fit the bounds
            var parts = new List<string> { "front", "side" };
            for (int f = 0; f < WalkFrameCount; f++) parts.Add("side_walk_" + f);
            for (int i = 0; i < parts.Count; i++)
            {
                string file = FindTextureFile(def, texPath + "/" + parts[i]);
                if (file == null) continue;
                if (!AlphaBounds(file, out int x0, out int y0, out int x1, out int y1, out int size)) continue;
                any = true;
                // normalize to a 256 reference so front/side of different sizes still combine
                float k = 256f / size;
                minX = Mathf.Min(minX, Mathf.RoundToInt(x0 * k)); minY = Mathf.Min(minY, Mathf.RoundToInt(y0 * k));
                maxX = Mathf.Max(maxX, Mathf.RoundToInt(x1 * k)); maxY = Mathf.Max(maxY, Mathf.RoundToInt(y1 * k));
                if (i == 0) foot = (y1 + 1) / (float)size;
            }
            if (!any) { CreatureLog.Debug("could not measure " + def.defName + ", using default bounds"); return; }
            BodyN = Rect.MinMaxRect(minX / 256f, minY / 256f, (maxX + 1) / 256f, (maxY + 1) / 256f);
            FootN = foot > 0f ? Mathf.Clamp(foot, 0.5f, 1f) : Mathf.Clamp(BodyN.yMax, 0.5f, 1f);
        }

        // Bounds in top-left-origin pixel coordinates.
        static bool AlphaBounds(string file, out int x0, out int y0, out int x1, out int y1, out int size)
        {
            x0 = y0 = x1 = y1 = size = 0;
            byte[] bytes = File.ReadAllBytes(file);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                if (!tex.LoadImage(bytes, false)) return false;
                int w = tex.width, h = tex.height;
                if (w < 8 || h < 8) return false;
                Color32[] px = tex.GetPixels32();
                int minX = w, maxX = -1, minRow = h, maxRow = -1;
                for (int row = 0; row < h; row++)
                {
                    int o = row * w;
                    for (int x = 0; x < w; x++)
                    {
                        if (px[o + x].a <= 24) continue;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (row < minRow) minRow = row;
                        if (row > maxRow) maxRow = row;
                    }
                }
                if (maxX < 0) return false;
                // Unity rows start at the bottom; convert to top-left origin.
                x0 = minX; x1 = maxX;
                y0 = h - 1 - maxRow; y1 = h - 1 - minRow;
                size = Mathf.Max(w, h);
                return true;
            }
            finally { UnityEngine.Object.Destroy(tex); }
        }

        static string FindTextureFile(CompanionSkinDef def, string relPath)
        {
            string rel = relPath.Replace('/', Path.DirectorySeparatorChar) + ".png";
            string f = def.modContentPack != null ? FindIn(def.modContentPack, rel) : null;
            if (f != null) return f;
            var mods = LoadedModManager.RunningModsListForReading;
            if (mods == null) return null;
            for (int i = mods.Count - 1; i >= 0; i--)
            {
                f = FindIn(mods[i], rel);
                if (f != null) return f;
            }
            return null;
        }

        static string FindIn(ModContentPack mod, string rel)
        {
            var folders = mod?.foldersToLoadDescendingOrder;
            if (folders == null) return null;
            for (int i = 0; i < folders.Count; i++)
            {
                try
                {
                    string f = Path.Combine(Path.Combine(folders[i], "Textures"), rel);
                    if (File.Exists(f)) return f;
                }
                catch { }
            }
            return null;
        }
    }
}
