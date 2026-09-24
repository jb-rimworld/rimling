using System;
using System.Runtime.CompilerServices;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // The approval card pinned above the chat input while PlanBroker holds a plan ("Rimling would like to…").
    // Buttons: "Do it" / "Not now" / "Allow all for X min" (X = settings.trustMinutesDefault). The last one approves
    // this card and lets Rimling's own brain act without cards for X real minutes (PlanBroker.Resolve(true, X)); it is
    // only offered where PlanBroker.CanGrantTrust allows it (never for outside AI programs or offers such as pacts).
    // When the three labels do not fit side by side, "Do it | Not now" stay on top and the trust button gets its own
    // full-width row.
    public static class PlanCardDrawer
    {
        const int MaxLines = 7;
        const float ButtonsH = 32f;
        const float ButtonGap = 6f;
        const float ButtonTextPad = 20f;
        static readonly Color CardBg = new Color(0.16f, 0.15f, 0.10f, 0.97f);
        static readonly Color CardBorder = new Color(1f, 0.86f, 0.45f, 0.8f);
        static readonly Color HighlightBorder = new Color(1f, 0.93f, 0.55f, 1f);

        // ---- button labels (cached per language and trust minutes; widths measured once) ----
        static string doLabel, notNowLabel, trustLabel, doTip, notNowTip, trustTip;
        static float widestLabel;
        static int labelsMinutes = -1;
        static LoadedLanguage labelsLang;

        static int TrustMinutes()
        {
            try { return RimlingMod.Settings?.TrustMinutesClamped ?? 5; } catch { return 5; }
        }

        static void EnsureLabels()
        {
            int mins = TrustMinutes();
            var lang = LanguageDatabase.activeLanguage;
            if (doLabel != null && mins == labelsMinutes && ReferenceEquals(lang, labelsLang)) return;
            labelsMinutes = mins;
            labelsLang = lang;
            doLabel = T("Rimling.UI.C2.PlanDo");
            notNowLabel = T("Rimling.UI.C2.PlanNotNow");
            trustLabel = T("Rimling.UI.C2.PlanTrust", mins);
            doTip = T("Rimling.UI.C2.PlanDoTip");
            notNowTip = T("Rimling.UI.C2.PlanNotNowTip");
            trustTip = T("Rimling.UI.C2.PlanTrustTip", mins);
            var font = Text.Font;
            Text.Font = GameFont.Small;
            widestLabel = Mathf.Max(Text.CalcSize(doLabel).x, Mathf.Max(Text.CalcSize(notNowLabel).x, Text.CalcSize(trustLabel).x));
            Text.Font = font;
        }

        static bool ShowTrust(PendingPlan p)
        {
            try { return PlanBroker.CanGrantTrust(p); } catch { return false; }
        }

        // Too narrow for the three labels side by side (two buttons always fit at the chat's minimum width).
        static bool Narrow(float innerWidth, bool trust)
        {
            if (!trust) return false;
            EnsureLabels();
            return (innerWidth - 2f * ButtonGap) / 3f < widestLabel + ButtonTextPad;
        }

        static float ButtonsAreaH(float innerWidth, bool trust) => Narrow(innerWidth, trust) ? ButtonsH * 2f + ButtonGap : ButtonsH;

        public static bool IsPending(PendingPlan p) => p != null && p.Decision == null && p.Calls != null && p.Calls.Count > 0;

        // Display text per call, built once: previews and the summary can carry model-written text (tool arguments,
        // pitches), so Unity markup is neutralised (no hidden or resized parts) and a preview's own line breaks are
        // indented under its bullet, so they can't pass for further steps. Only the batch tool's preview really lists
        // one step per line; those lines keep their own bullets.
        static readonly ConditionalWeakTable<PlannedCall, string> lineCache = new ConditionalWeakTable<PlannedCall, string>();
        static readonly ConditionalWeakTable<PendingPlan, string> summaryCache = new ConditionalWeakTable<PendingPlan, string>();

        static string Line(PlannedCall c)
        {
            if (c == null) return "- ?";
            return lineCache.GetValue(c, BuildLine);
        }

        static string BuildLine(PlannedCall c)
        {
            string raw = string.IsNullOrEmpty(c.Preview) ? c.Tool ?? "?" : c.Preview;
            string[] parts = SafeText(raw).Replace("\r", "").Replace('\t', ' ').Split('\n');
            bool batch = c.Tool == "apply_actions";
            var sb = new System.Text.StringBuilder();
            bool firstLine = true;
            foreach (var part in parts)
            {
                string t = part.Trim();
                if (t.Length == 0) continue;
                if (t.StartsWith("- ")) t = t.Substring(2).TrimStart();
                if (!firstLine) sb.Append('\n');
                sb.Append(firstLine || batch ? "- " : "     ").Append(t);
                firstLine = false;
            }
            return firstLine ? "- " + (c.Tool ?? "?") : sb.ToString();
        }

        static string Summary(PendingPlan p)
        {
            if (p == null || string.IsNullOrEmpty(p.Summary)) return null;
            return summaryCache.GetValue(p, pp => SafeText(pp.Summary ?? "").Replace("\r", "").Replace('\n', ' ').Trim());
        }

        // Plans held for an outside program (MCP client, no Rimling turn behind it) must not appear under Rimling's
        // name. Holds of Rimling's own subscription (CLI) turns carry their turn.
        static string Title(PendingPlan p) =>
            p != null && p.Caller == ToolCaller.Mcp && p.Turn == null ? T("Rimling.UI.Plan.TitleForeign") : T("Rimling.UI.Plan.Title");

        public static float Height(PendingPlan p, float width, float maxHeight)
        {
            if (!IsPending(p)) return 0f;
            float tw = width - 20f;
            float h = 10f + 26f;
            Text.Font = GameFont.Tiny;
            var summary = Summary(p);
            if (!string.IsNullOrEmpty(summary)) h += Text.CalcHeight(summary, tw) + 2f;
            int n = SafeCount(p);
            for (int i = 0; i < n && i < MaxLines; i++) h += Text.CalcHeight(Line(SafeGet(p, i)), tw) + 1f;
            if (n > MaxLines) h += 16f;
            if (p.Waiter != null) h += 16f;
            Text.Font = GameFont.Small;
            h += ButtonsAreaH(tw, ShowTrust(p)) + 12f;
            return Mathf.Min(h, maxHeight);
        }

        static int SafeCount(PendingPlan p) { try { return p.Calls.Count; } catch { return 0; } }
        static PlannedCall SafeGet(PendingPlan p, int i) { try { return i < p.Calls.Count ? p.Calls[i] : null; } catch { return null; } }

        // highlight: 0..1, pulses the border while the card has just appeared (chat opened with a pending plan, or a
        // new plan arrived) so the player's eye finds it.
        public static void Draw(Rect r, PendingPlan p, float highlight = 0f)
        {
            if (!IsPending(p)) return;
            Widgets.DrawBoxSolid(r, CardBg);
            if (highlight > 0.001f)
            {
                float pulse = 0.55f + 0.45f * Mathf.Sin(Time.realtimeSinceStartup * 7f);
                float a = Mathf.Clamp01(highlight) * pulse;
                Widgets.DrawBoxSolid(r, new Color(1f, 0.85f, 0.35f, 0.12f * a));
                GUI.color = new Color(HighlightBorder.r, HighlightBorder.g, HighlightBorder.b, Mathf.Lerp(0.8f, 1f, a));
                Widgets.DrawBox(r, 3);
            }
            else
            {
                GUI.color = CardBorder;
                Widgets.DrawBox(r, 1);
            }
            GUI.color = Color.white;
            var inner = r.ContractedBy(10f);
            float y = inner.y;
            Text.Font = GameFont.Small;
            LabelColored(new Rect(inner.x, y, inner.width, 24f), Title(p), Warn);
            y += 26f;

            bool trust = ShowTrust(p);
            float buttonsAreaH = ButtonsAreaH(inner.width, trust);
            float listBottom = inner.yMax - buttonsAreaH - 4f;
            Text.Font = GameFont.Tiny;
            var summary = Summary(p);
            int n = SafeCount(p);
            if (!string.IsNullOrEmpty(summary))
            {
                float sh = Text.CalcHeight(summary, inner.width);
                // The change lines matter more than the summary (which mostly repeats them): when both do not fit,
                // leave the summary out instead of showing "...and N more steps" for a single change.
                float linesH = 0f;
                for (int i = 0; i < n && i < Math.Min(MaxLines, 2); i++) { var c = SafeGet(p, i); if (c != null) linesH += Text.CalcHeight(Line(c), inner.width) + 1f; }
                if (y + sh + 2f + linesH > listBottom) summary = null;
            }
            if (!string.IsNullOrEmpty(summary))
            {
                float sh = Text.CalcHeight(summary, inner.width);
                GUI.color = Grey;
                Widgets.Label(new Rect(inner.x, y, inner.width, sh), summary);
                GUI.color = Color.white;
                y += sh + 2f;
            }
            int shown = 0;
            for (int i = 0; i < n && i < MaxLines; i++)
            {
                var c = SafeGet(p, i);
                if (c == null) continue;
                string line = Line(c);
                float lh = Text.CalcHeight(line, inner.width);
                if (y + lh > listBottom - (n > i + 1 ? 16f : 0f)) break;
                GUI.color = c.Tier == ToolTier.Observe || c.Tier == ToolTier.Help ? Color.white : TierColor(c.Tier);
                Widgets.Label(new Rect(inner.x, y, inner.width, lh), line);
                y += lh + 1f;
                shown = i + 1;
            }
            GUI.color = Color.white;
            if (shown < n && y + 16f <= listBottom)
            {
                var more = new Rect(inner.x, y, inner.width, 16f);
                LabelColored(more, T("Rimling.UI.Plan.More", n - shown), Grey);
                if (Mouse.IsOver(more))
                {
                    var sb = new System.Text.StringBuilder();
                    for (int i = 0; i < n; i++) { var c = SafeGet(p, i); if (c != null) sb.AppendLine(Line(c)); }
                    TooltipHandler.TipRegion(more, sb.ToString());
                }
                y += 16f;
            }
            if (p.Waiter != null && y + 16f <= listBottom)
            {
                int left = Mathf.Max(0, Mathf.RoundToInt((float)(180.0 - (PlanBroker.RealtimeApprox() - p.CreatedAt))));
                LabelColored(new Rect(inner.x, y, inner.width, 16f), T("Rimling.UI.Plan.Waiting", left), Grey);
            }
            Text.Font = GameFont.Small;

            DrawButtons(inner, trust);
        }

        static void DrawButtons(Rect inner, bool trust)
        {
            EnsureLabels();
            Text.Font = GameFont.Small;
            Rect yes, no, all = default(Rect);
            if (!trust)
            {
                float bw = (inner.width - ButtonGap) / 2f;
                yes = new Rect(inner.x, inner.yMax - ButtonsH, bw, ButtonsH);
                no = new Rect(yes.xMax + ButtonGap, yes.y, bw, ButtonsH);
            }
            else if (!Narrow(inner.width, true))
            {
                float bw = (inner.width - 2f * ButtonGap) / 3f;
                yes = new Rect(inner.x, inner.yMax - ButtonsH, bw, ButtonsH);
                no = new Rect(yes.xMax + ButtonGap, yes.y, bw, ButtonsH);
                all = new Rect(no.xMax + ButtonGap, yes.y, bw, ButtonsH);
            }
            else
            {
                // Two rows: the quick yes/no on top, the trust button full width below so its longer label fits.
                float topY = inner.yMax - ButtonsAreaH(inner.width, true);
                float bw = (inner.width - ButtonGap) / 2f;
                yes = new Rect(inner.x, topY, bw, ButtonsH);
                no = new Rect(yes.xMax + ButtonGap, topY, bw, ButtonsH);
                all = new Rect(inner.x, inner.yMax - ButtonsH, inner.width, ButtonsH);
            }
            TooltipHandler.TipRegion(yes, doTip);
            TooltipHandler.TipRegion(no, notNowTip);
            if (Widgets.ButtonText(yes, doLabel)) { Resolve(true, 0); return; }
            if (Widgets.ButtonText(no, notNowLabel)) { Resolve(false, 0); return; }
            if (trust)
            {
                TooltipHandler.TipRegion(all, trustTip);
                if (Widgets.ButtonText(all, trustLabel)) Resolve(true, labelsMinutes > 0 ? labelsMinutes : TrustMinutes());
            }
        }

        // trustMinutes > 0: "Allow all for X min" (PlanBroker.Resolve(true, X)); 0: a plain "Do it" / "Not now".
        static void Resolve(bool accept, int trustMinutes)
        {
            try
            {
                if (trustMinutes > 0) PlanBroker.Resolve(accept, trustMinutes);
                else PlanBroker.Resolve(accept);
            }
            catch (Exception e) { UiLog.Warn("plan resolve", e); }
            try { RimlingServices.Creature?.React(accept ? CreatureMood.Happy : CreatureMood.Neutral, 1.5f); } catch { }
            if (accept && trustMinutes > 0)
            {
                try { RimlingServices.Creature?.Emote("heart", 2f); } catch { }
            }
        }
    }
}
