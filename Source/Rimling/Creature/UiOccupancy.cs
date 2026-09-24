using System;
using System.Collections.Generic;
using HarmonyLib;
using Rimling.Core.Compat;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // Which parts of the screen (UI space) are in use and must not be covered by the creature.
    // Hard rects: interactive HUD + every open window (except our own, float menus and transient
    // tooltips/toasts). Soft rects: non-interactive text the creature should rather not sit on.
    // Formulas verified against the RimWorld 1.6 decompile (see research/ui-overlay-audio.md §3).
    public static class UiOccupancy
    {
        public static readonly List<Rect> Hard = new List<Rect>(32);
        public static readonly List<Rect> Soft = new List<Rect>(4);
        public static int Version { get; private set; }

        const float Interval = 0.25f;   // recompute at most 4x per second
        static float lastComputed = -999f;
        static int lastSw, lastSh;
        static int expansionCount = -1;

        static bool readoutAccessTried;
        static AccessTools.FieldRef<MapInterface, ResourceReadout> mapReadoutRef;
        static AccessTools.FieldRef<ResourceReadout, float> readoutHeightRef;

        // Recomputes when stale (or when forced / the screen size changed) and returns the hard rects.
        public static List<Rect> Compute(bool force = false)
        {
            float now = Time.realtimeSinceStartup;
            int sw = Verse.UI.screenWidth, sh = Verse.UI.screenHeight;
            if (!force && now - lastComputed < Interval && sw == lastSw && sh == lastSh) return Hard;
            lastComputed = now; lastSw = sw; lastSh = sh;
            Hard.Clear();
            Soft.Clear();
            try
            {
                var root = Find.UIRoot;
                if (root is UIRoot_Play && Current.ProgramState == ProgramState.Playing && Current.Game != null) CollectPlay(sw, sh);
                else if (root is UIRoot_Entry) CollectEntry(sw, sh);
                CollectWindows();
            }
            catch (Exception e) { CreatureLog.Error("occupancy", e); }
            Version++;
            return Hard;
        }

        public static bool OverlapsHard(Rect r)
        {
            for (int i = 0; i < Hard.Count; i++) if (Hard[i].Overlaps(r)) return true;
            return false;
        }

        public static float HardOverlapArea(Rect r)
        {
            float sum = 0f;
            for (int i = 0; i < Hard.Count; i++) sum += RectUtil.IntersectionArea(Hard[i], r);
            return sum;
        }

        public static float SoftOverlapArea(Rect r)
        {
            float sum = 0f;
            for (int i = 0; i < Soft.Count; i++) sum += RectUtil.IntersectionArea(Soft[i], r);
            return sum;
        }

        // ---------------- in-game HUD ----------------
        static void CollectPlay(int sw, int sh)
        {
            // main buttons bar (MainButtonsRoot: y = screenHeight - 35)
            Hard.Add(new Rect(0f, sh - 35f, sw, 35f));

            bool worldView = false;
            try { worldView = GameCompat.WorldSelected; } catch { }
            bool mapView = !worldView && Find.CurrentMap != null;

            // colonist bar: bounding box of the live draw locations (+ name labels below the portraits)
            try
            {
                var bar = Find.ColonistBar;
                if (bar != null && sw >= 800 && sh >= 500)
                {
                    var locs = bar.DrawLocs;
                    if (locs != null && locs.Count > 0)
                    {
                        Vector2 size = bar.Size;
                        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
                        for (int i = 0; i < locs.Count; i++)
                        {
                            var l = locs[i];
                            if (l.x < minX) minX = l.x;
                            if (l.y < minY) minY = l.y;
                            if (l.x + size.x > maxX) maxX = l.x + size.x;
                            if (l.y + size.y > maxY) maxY = l.y + size.y;
                        }
                        Hard.Add(Rect.MinMaxRect(minX - 8f, minY - 6f, maxX + 8f, maxY + 24f));
                    }
                }
            }
            catch { }

            // right column: global controls (bottom), letters above them, alerts above the letters
            try
            {
                var letters = Current.Game.letterStack;
                int letterCount = letters?.LettersListForReading?.Count ?? 0;
                float lettersTop = letters != null ? letters.LastTopY : sh - 200f;
                if (lettersTop <= 0f || lettersTop > sh) lettersTop = sh - 200f;
                float alertsH = 0f;
                try { alertsH = Find.Alerts?.AlertsHeight ?? 0f; } catch { }
                float gcWidth = worldView ? 252f : 234f;
                float gcTop = Mathf.Clamp(lettersTop + 42f * letterCount, sh - 35f - 420f, sh - 35f - 150f);
                Hard.Add(new Rect(sw - gcWidth, gcTop, gcWidth, sh - 35f - gcTop));
                if (letterCount > 0 && gcTop > lettersTop) Hard.Add(new Rect(sw - 64f, lettersTop - 4f, 64f, gcTop - lettersTop + 4f));
                if (alertsH > 0f) Hard.Add(new Rect(sw - 160f, lettersTop - alertsH - 6f, 160f, alertsH + 10f));
            }
            catch { }

            if (mapView)
            {
                // resource readout, top-left: actual drawn height when readable, static bound otherwise
                Hard.Add(new Rect(0f, 0f, 134f, 7f + ResourceReadoutHeight(sh) + 10f));

                // mouseover readout (terrain/temperature text, bottom-left) — only while nothing is open there
                try
                {
                    if (Find.MainTabsRoot?.OpenTab == null)
                        Hard.Add(new Rect(0f, sh - 65f - 170f, 340f, 200f));   // players read this constantly: never cover it
                }
                catch { }
            }

            // inspect pane tabs are drawn above the pane window (the pane itself is a Window)
            try
            {
                if (Find.MainTabsRoot?.OpenTab == MainButtonDefOf.Inspect)
                    Hard.Add(new Rect(0f, sh - 35f - 165f - 32f, 480f, 32f));
            }
            catch { }

            // gizmo grid (commands of the selection / architect designators). HeightDrawnRecently is
            // measured from the screen bottom (GizmoGridDrawer: heightDrawn = screenHeight - rowY).
            float gh = GizmoGridDrawer.HeightDrawnRecently;
            if (gh > 0f)
            {
                float top = sh - gh - 6f;
                float left = 0f, right = sw - 140f;
                if (GizmoGridTracker.TryGetExtent(out float l, out float r)) { left = Mathf.Max(0f, l); right = r; }
                Hard.Add(Rect.MinMaxRect(left, top, right, sh - 35f));
            }
        }

        static float ResourceReadoutHeight(int sh)
        {
            float bound = sh - 7f - 200f;
            try
            {
                if (!readoutAccessTried)
                {
                    readoutAccessTried = true;
                    mapReadoutRef = AccessTools.FieldRefAccess<MapInterface, ResourceReadout>("resourceReadout");
                    readoutHeightRef = AccessTools.FieldRefAccess<ResourceReadout, float>("lastDrawnHeight");
                }
                if (mapReadoutRef == null || readoutHeightRef == null) return bound;
                var mapUi = Find.MapUI;
                var readout = mapUi != null ? mapReadoutRef(mapUi) : null;
                if (readout == null) return bound;
                float h = readoutHeightRef(readout);
                if (h <= 1f) return bound;
                return Mathf.Min(h, bound);
            }
            catch
            {
                mapReadoutRef = null; readoutHeightRef = null;
                return bound;
            }
        }

        // ---------------- main menu ----------------
        static void CollectEntry(int sw, int sh)
        {
            bool worldSelected = false;
            try { worldSelected = GameCompat.WorldSelected; } catch { }
            if (worldSelected || LongEventHandler.AnyEventNowOrWaiting) return;
            var ws = Find.WindowStack;
            if (ws != null)
                for (int i = 0; i < ws.Count; i++)
                    if (ws[i].layer == WindowLayer.Dialog && !ws[i].IsDebug) return;   // MainMenuDrawer is hidden then

            // button pane (MainMenuDrawer: 450x550, 30 px from the right, centred + 50)
            float paneY = sh / 2f - 550f / 2f + 50f;
            Hard.Add(new Rect(sw - 450f - 30f - 8f, paneY - 8f, 450f + 16f, 550f + 16f));

            // title + credit line above the pane
            float tw = 1032f, th = 146f;
            if (tw > sw) { th *= sw / tw; tw = sw; }
            tw *= 0.5f; th *= 0.5f;
            Hard.Add(new Rect(sw - tw - 50f - 8f, paneY - 30f - th - 4f, tw + 58f, th + 34f));

            // Ludeon logo (top right) and version info (top left)
            Hard.Add(new Rect(sw - 8f - 200f, 8f, 200f, 58f));
            Hard.Add(new Rect(10f, 10f, 330f, 90f));

            // translation info box (only shown for non-English languages)
            try
            {
                if (LanguageDatabase.activeLanguage != null && LanguageDatabase.activeLanguage != LanguageDatabase.defaultLanguage)
                    Hard.Add(new Rect(8f, 100f, 300f, 400f));
            }
            catch { }

            // expansion icons (bottom left)
            if (expansionCount < 0)
            {
                expansionCount = 0;
                try
                {
                    var all = ModLister.AllExpansions;
                    for (int i = 0; i < all.Count; i++) if (!all[i].isCore) expansionCount++;
                }
                catch { }
            }
            if (expansionCount > 0)
                Hard.Add(new Rect(8f, sh - 96f - 8f, 32f + 64f * expansionCount + (expansionCount - 1) * 16f, 96f));
        }

        // ---------------- windows (both scenes) ----------------
        static void CollectWindows()
        {
            var ws = Find.WindowStack;
            if (ws == null) return;
            for (int i = 0; i < ws.Count; i++)
            {
                var w = ws[i];
                if (w == null) continue;
                if (w is Window_RimlingOverlay) continue;                               // our own body/bubble/choice windows
                if (w is FloatMenu) continue;                                            // transient, opens at the mouse
                if (w is ImmediateWindow && w.layer == WindowLayer.Super) continue;       // tooltips, toasts, drag icons
                var r = w.windowRect;
                if (r.width < 4f || r.height < 4f) continue;
                Hard.Add(r);
            }
        }
    }
}
