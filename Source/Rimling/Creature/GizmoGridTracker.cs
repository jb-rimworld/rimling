using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // Measures the real screen area of the gizmo (command) grid. RimWorld only exposes its height
    // (GizmoGridDrawer.HeightDrawnRecently); without the width the whole bottom band would count as
    // occupied whenever anything is selected and the creature would flee on every click on a pawn.
    // Postfix on GizmoGridDrawer.DrawGizmoGrid replays the (verified 1.6) row layout on Repaint.
    [HarmonyPatch(typeof(GizmoGridDrawer), nameof(GizmoGridDrawer.DrawGizmoGrid))]
    public static class GizmoGridTracker
    {
        static FieldInfo firstGizmosField, shrinkableField;
        static bool fieldsTried, broken;
        static float xMin, xMax;
        static int frame = -100;

        // Horizontal extent of the grid drawn during the last couple of frames.
        public static bool TryGetExtent(out float left, out float right)
        {
            left = xMin; right = xMax;
            return !broken && Time.frameCount <= frame + 2 && right > left;
        }

        static void Postfix(float startX)
        {
            if (broken || Event.current == null || Event.current.type != EventType.Repaint) return;
            try
            {
                if (!fieldsTried)
                {
                    fieldsTried = true;
                    firstGizmosField = AccessTools.Field(typeof(GizmoGridDrawer), "firstGizmos");
                    shrinkableField = AccessTools.Field(typeof(GizmoGridDrawer), "shrinkableCommands");
                }
                float limit = Verse.UI.screenWidth - 147f;           // same constant as the game's layout
                float maxWidth = limit - startX;
                float right = startX;
                var list = firstGizmosField?.GetValue(null) as List<Gizmo>;
                if (list == null) { broken = true; return; }
                float x = startX;
                for (int i = 0; i < list.Count; i++)
                {
                    var g = list[i];
                    if (g == null || !g.Visible) continue;
                    float w = g.GetWidth(maxWidth);
                    if (x + w > limit) x = startX;
                    x += w + 5f;
                    if (x > right) right = x;
                }
                // shrunk commands only appear with several full rows: then the grid spans the full width
                if (shrinkableField?.GetValue(null) is List<Command> shr && shr.Count > 0) right = limit;
                xMin = startX - 12f;
                xMax = Mathf.Min(right + 4f, limit + 4f);
                frame = Time.frameCount;
            }
            catch (Exception e)
            {
                broken = true;   // fall back to the conservative full-width estimate
                CreatureLog.Error("gizmo grid tracker", e);
            }
        }
    }
}
