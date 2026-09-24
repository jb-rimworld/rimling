using System;
using System.Collections.Generic;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Rimling.Tools.Colony
{
    // Timed, non-dev visual highlights ("look here!"): off-screen arrow + circle + colonist-bar highlight for things,
    // outlined cells for areas. Vanilla highlighters last one frame, so we re-issue them every frame from
    // RimlingRuntime.OnUpdate (main thread, also while paused). Cleared automatically when the game/map changes.
    internal static class HighlightService
    {
        sealed class Entry
        {
            public GlobalTargetInfo target;
            public Map map;
            public List<IntVec3> cells;
            public float until;
        }

        static readonly List<Entry> entries = new List<Entry>();
        static bool hooked;
        static float lastError;
        static readonly Color CellColor = new Color(0.45f, 0.9f, 1f, 1f);

        public static int ActiveCount => entries.Count;

        public static void EnsureHooked()
        {
            if (hooked) return;
            hooked = true;
            RimlingRuntime.OnUpdate += Update;
        }

        public static void Add(GlobalTargetInfo target, List<IntVec3> cells, Map map, float seconds)
        {
            EnsureHooked();
            if (entries.Count > 60) entries.RemoveRange(0, entries.Count - 60);
            entries.Add(new Entry { target = target, cells = cells, map = map, until = Time.realtimeSinceStartup + seconds });
        }

        public static void Clear() => entries.Clear();

        static void Update()
        {
            if (entries.Count == 0) return;
            try
            {
                if (Current.ProgramState != ProgramState.Playing || Current.Game == null) { entries.Clear(); return; }
                float now = Time.realtimeSinceStartup;
                entries.RemoveAll(e => e.until < now || (e.target.HasThing && (e.target.Thing == null || e.target.Thing.Destroyed)) ||
                                       (e.map != null && !Find.Maps.Contains(e.map)));
                Map cur = Find.CurrentMap;
                bool drawingMap = GameCompat.DrawingMap;
                for (int i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    if (e.target.IsValid) TargetHighlighter.Highlight(e.target, arrow: true, colonistBar: true, circleOverlay: true);
                    if (e.cells != null && e.cells.Count > 0 && drawingMap && e.map == cur)
                        GenDraw.DrawFieldEdges(e.cells, CellColor);
                }
            }
            catch (Exception ex)
            {
                // never spam: at most one log line per minute, and drop the highlights that caused it
                if (Time.realtimeSinceStartup - lastError > 60f) { lastError = Time.realtimeSinceStartup; RLog.Exception("highlight update", ex); }
                entries.Clear();
            }
        }
    }
}
