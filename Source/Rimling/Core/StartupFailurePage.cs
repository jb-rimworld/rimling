using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace Rimling.Core
{
    // Shown instead of the settings window when the settings page threw while drawing (or is missing): it says so in plain words, lists what failed and lets the player copy a support report. Deliberately
    // independent of the UI module (which may be the part that is broken); uses only vanilla widgets.
    public static class StartupFailurePage
    {
        static readonly HashSet<string> logged = new HashSet<string>();
        static string copiedAt;
        static Vector2 scroll;

        // Records a failure of something that should never fail (once per place and message, so a failing page that is
        // drawn every frame writes one log line, not thousands).
        public static void Note(string where, Exception e)
        {
            string key = where + "|" + e?.GetType().Name + "|" + e?.Message;
            lock (logged)
            {
                if (!logged.Add(key)) return;
                if (logged.Count > 50) return;
            }
            StartupReport.Fail(StartupReport.AreaCore, where, e);
            RLog.Exception(where, e);
        }

        static string Tr(string key, string english)
        {
            try { return key.CanTranslate() ? key.Translate().Resolve() : english; } catch { return english; }
        }

        public static void Draw(Rect inRect, RimlingSettings s)
        {
            float y = inRect.y;
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(inRect.x, y, inRect.width, 34f), Tr("Rimling.Fail.Title", "Rimling did not start properly"));
            Text.Font = GameFont.Small;
            y += 40f;
            string body = Tr("Rimling.Fail.Body", "Part of Rimling failed while the game was loading. The rest of your game is not affected. Copy the report below into a bug report: it contains no keys, no chat text and no personal file paths.");
            float bh = Text.CalcHeight(body, inRect.width);
            Widgets.Label(new Rect(inRect.x, y, inRect.width, bh), body);
            y += bh + 8f;
            if (Widgets.ButtonText(new Rect(inRect.x, y, 260f, 32f), Tr("Rimling.Fail.Copy", "Copy support report")))
            {
                try { GUIUtility.systemCopyBuffer = SupportReport.Build(); copiedAt = "ok"; }
                catch (Exception e) { RLog.Exception("copy support report", e); copiedAt = null; }
            }
            if (copiedAt != null) Widgets.Label(new Rect(inRect.x + 270f, y + 4f, inRect.width - 270f, 28f), Tr("Rimling.Fail.Copied", "Copied."));
            y += 40f;
            var failed = StartupReport.Snapshot();
            failed.RemoveAll(i => i.Ok);
            var view = new Rect(0f, 0f, inRect.width - 20f, Mathf.Max(failed.Count * 44f, 10f));
            var outRect = new Rect(inRect.x, y, inRect.width, inRect.yMax - y);
            Widgets.BeginScrollView(outRect, ref scroll, view);
            float yy = 0f;
            foreach (var i in failed)
            {
                GUI.color = new Color(1f, 0.85f, 0.35f);
                Text.Font = GameFont.Tiny;
                Widgets.Label(new Rect(0f, yy, view.width, 44f), "[" + i.Area + "] " + i.Name + ": " + SupportReport.Redact(i.Detail ?? ""));
                yy += 44f;
            }
            GUI.color = Color.white;
            Text.Font = GameFont.Small;
            Widgets.EndScrollView();
        }
    }
}
