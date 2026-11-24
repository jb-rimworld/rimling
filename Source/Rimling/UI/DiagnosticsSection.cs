using System;
using System.Collections.Generic;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // Bottom of the Advanced tab: what started, which patches were skipped, and the redacted support report.
    public static class DiagnosticsSection
    {
        static string copiedMsg;
        static float copiedUntil;

        public static void Draw(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.Up.Diag.Title"));
            int pOk = StartupReport.Count(StartupReport.AreaPatch, true), pBad = StartupReport.Count(StartupReport.AreaPatch, false);
            Note(l, T("Rimling.Up.Diag.Patches", pOk, pOk + pBad, StartupReport.PatchMethodsApplied), pBad == 0 ? Good : Warn);
            int mOk = StartupReport.Count(StartupReport.AreaModule, true), mBad = StartupReport.Count(StartupReport.AreaModule, false);
            Note(l, T("Rimling.Up.Diag.Modules", mOk, mOk + mBad), mBad == 0 ? Good : Warn);
            int shown = 0;
            foreach (var i in StartupReport.Snapshot())
            {
                if (i.Ok) continue;
                if (shown++ >= 10) { Note(l, T("Rimling.Up.Diag.More"), Grey); break; }
                Note(l, "   [" + i.Area + "] " + SafeText(i.Name) + ": " + SafeText(SupportReport.Redact(i.Detail ?? "")), Warn);
            }
            if (!StartupReport.AnyProblem) Note(l, T("Rimling.Up.Diag.AllFine"), Grey);
            Note(l, T("Rimling.Up.Diag.ReportNote"));
            if (Widgets.ButtonText(l.GetRect(30f).LeftPart(0.45f), T("Rimling.Up.Diag.Copy")))
            {
                try
                {
                    GUIUtility.systemCopyBuffer = SupportReport.Build();
                    copiedMsg = T("Rimling.Up.Diag.Copied");
                    copiedUntil = Time.realtimeSinceStartup + 5f;
                }
                catch (Exception e) { UiLog.Warn("copy support report", e); }
            }
            if (!string.IsNullOrEmpty(copiedMsg) && Time.realtimeSinceStartup < copiedUntil) Note(l, copiedMsg, Good);
        }
    }
}
