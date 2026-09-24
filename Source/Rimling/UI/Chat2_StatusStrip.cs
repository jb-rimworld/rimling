using System;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // Thin rows under the chat header while Rimling may act on its own for a while:
    //   - time trust from a plan card ("Allow all for X min", PlanBroker.TrustSecondsLeft) with an "End now" link
    //     (PlanBroker.RevokeTrust)
    //   - a temporary autopilot ("take over for a while", IBrainService.TemporaryAutopilotSecondsLeft) with a link to
    //     take back control.
    // Nothing fires when trust runs out, so the rows poll every frame (a lock and a stopwatch read, no allocations
    // except the countdown text, rebuilt once per second).
    internal sealed class Chat2_StatusStrip
    {
        public const float RowH = 22f;
        static readonly Color TrustBg = new Color(0.30f, 0.25f, 0.08f, 0.55f);
        static readonly Color AutoBg = new Color(0.10f, 0.22f, 0.30f, 0.55f);

        int trustShownSecs = -1, autoShownSecs = -1;
        string trustText, autoText;
        LoadedLanguage textLang;

        static double TrustLeft()
        {
            try { return PlanBroker.TrustSecondsLeft; } catch { return 0; }
        }

        static float AutoLeft(IBrainService brain)
        {
            if (brain == null) return 0f;
            try { return brain.TemporaryAutopilotActive ? Mathf.Max(1f, brain.TemporaryAutopilotSecondsLeft) : 0f; }
            catch { return 0f; }
        }

        public float Height(IBrainService brain)
        {
            int rows = 0;
            if (TrustLeft() > 0) rows++;
            if (AutoLeft(brain) > 0f) rows++;
            return rows == 0 ? 0f : rows * (RowH + 2f);
        }

        // "4:59", "1:02:03"
        static string Clock(int secs)
        {
            secs = Math.Max(0, secs);
            int h = secs / 3600, m = secs / 60 % 60, sec = secs % 60;
            return h > 0 ? h + ":" + m.ToString("00") + ":" + sec.ToString("00") : m + ":" + sec.ToString("00");
        }

        public void Draw(Rect r, IBrainService brain, Action<string> status)
        {
            var lang = LanguageDatabase.activeLanguage;
            if (!ReferenceEquals(lang, textLang)) { textLang = lang; trustShownSecs = -1; autoShownSecs = -1; }
            float y = r.y;
            double trust = TrustLeft();
            if (trust > 0)
            {
                int secs = Mathf.CeilToInt((float)trust);
                if (secs != trustShownSecs) { trustShownSecs = secs; trustText = T("Rimling.UI.C2.TrustActive", Clock(secs)); }
                if (Row(new Rect(r.x, y, r.width, RowH), TrustBg, Warn, trustText, T("Rimling.UI.C2.TrustTip"),
                        T("Rimling.UI.C2.TrustStop"), T("Rimling.UI.C2.TrustStopTip")))
                {
                    try { PlanBroker.RevokeTrust(); status?.Invoke(T("Rimling.UI.C2.TrustStopped")); }
                    catch (Exception e) { UiLog.Warn("revoke trust", e); }
                }
                y += RowH + 2f;
            }
            float auto = AutoLeft(brain);
            if (auto > 0f)
            {
                int secs = Mathf.CeilToInt(auto);
                if (secs != autoShownSecs) { autoShownSecs = secs; autoText = T("Rimling.UI.C2.TempAuto", Clock(secs)); }
                if (Row(new Rect(r.x, y, r.width, RowH), AutoBg, Accent, autoText, T("Rimling.UI.C2.TempAutoTip"),
                        T("Rimling.UI.C2.TempAutoStop"), T("Rimling.UI.C2.TempAutoStopTip")))
                {
                    try { brain.StopTemporaryAutopilot(); status?.Invoke(T("Rimling.UI.C2.TempAutoStopped")); }
                    catch (Exception e) { UiLog.Warn("stop temp autopilot", e); }
                }
            }
        }

        // One row: tinted background, text on the left, a link-style button on the right. True when the link is clicked.
        static bool Row(Rect r, Color bg, Color fg, string text, string tip, string link, string linkTip)
        {
            Widgets.DrawBoxSolid(r, bg);
            Text.Font = GameFont.Tiny;
            float linkW = Mathf.Min(Text.CalcSize(link).x + 16f, r.width * 0.45f);
            var linkRect = new Rect(r.xMax - linkW - 2f, r.y + 1f, linkW, r.height - 2f);
            var textRect = new Rect(r.x + 6f, r.y, r.width - linkW - 12f, r.height);
            Text.Anchor = TextAnchor.MiddleLeft;
            Text.WordWrap = false;
            GUI.color = fg;
            Widgets.Label(textRect, text.Truncate(textRect.width));
            GUI.color = Color.white;
            Text.WordWrap = true;
            if (!string.IsNullOrEmpty(tip)) TooltipHandler.TipRegion(textRect, tip);
            bool over = Mouse.IsOver(linkRect);
            if (over) Widgets.DrawHighlight(linkRect);
            GUI.color = over ? Color.white : Accent;
            Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(linkRect, link);
            // underline so it reads as a link
            float lw = Mathf.Min(Text.CalcSize(link).x, linkRect.width - 4f);
            Widgets.DrawLineHorizontal(linkRect.center.x - lw / 2f, linkRect.yMax - 3f, lw);
            GUI.color = Color.white;
            Text.Anchor = TextAnchor.UpperLeft;
            Text.Font = GameFont.Small;
            if (!string.IsNullOrEmpty(linkTip)) TooltipHandler.TipRegion(linkRect, linkTip);
            return Widgets.ButtonInvisible(linkRect);
        }
    }
}
