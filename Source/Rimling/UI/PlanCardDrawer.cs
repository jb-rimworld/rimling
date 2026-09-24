using System;
using System.Runtime.CompilerServices;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // The approval card pinned above the chat input while PlanBroker holds a plan ("Rimling would like to…").
    public static class PlanCardDrawer
    {
        const int MaxLines = 7;
        const float ButtonsH = 32f;
        const float ButtonGap = 6f;
        const float NarrowButtonW = 100f;   // below this per-button width, the 3 buttons wrap onto 2 rows
        static readonly Color CardBg = new Color(0.16f, 0.15f, 0.10f, 0.97f);
        static readonly Color CardBorder = new Color(1f, 0.86f, 0.45f, 0.8f);

        // At the chat window's minimum width the card is too narrow for "Yes / Do all / Better not" side by side.
        static bool Narrow(float innerWidth) => (innerWidth - 16f) / 3f < NarrowButtonW;
        static float ButtonsAreaH(float innerWidth) => Narrow(innerWidth) ? ButtonsH * 2f + ButtonGap : ButtonsH;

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
            h += ButtonsAreaH(tw) + 12f;
            return Mathf.Min(h, maxHeight);
        }

        static int SafeCount(PendingPlan p) { try { return p.Calls.Count; } catch { return 0; } }
        static PlannedCall SafeGet(PendingPlan p, int i) { try { return i < p.Calls.Count ? p.Calls[i] : null; } catch { return null; } }

        public static void Draw(Rect r, PendingPlan p)
        {
            if (!IsPending(p)) return;
            Widgets.DrawBoxSolid(r, CardBg);
            GUI.color = CardBorder;
            Widgets.DrawBox(r, 1);
            GUI.color = Color.white;
            var inner = r.ContractedBy(10f);
            float y = inner.y;
            Text.Font = GameFont.Small;
            LabelColored(new Rect(inner.x, y, inner.width, 24f), Title(p), Warn);
            y += 26f;

            float buttonsAreaH = ButtonsAreaH(inner.width);
            float listBottom = inner.yMax - buttonsAreaH - 4f;
            Text.Font = GameFont.Tiny;
            var summary = Summary(p);
            if (!string.IsNullOrEmpty(summary))
            {
                float sh = Text.CalcHeight(summary, inner.width);
                GUI.color = Grey;
                Widgets.Label(new Rect(inner.x, y, inner.width, sh), summary);
                GUI.color = Color.white;
                y += sh + 2f;
            }
            int n = SafeCount(p);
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

            if (!Narrow(inner.width))
            {
                float bw = (inner.width - 16f) / 3f;
                var yes = new Rect(inner.x, inner.yMax - ButtonsH, bw, ButtonsH);
                var all = new Rect(inner.x + bw + 8f, inner.yMax - ButtonsH, bw, ButtonsH);
                var no = new Rect(inner.x + 2f * (bw + 8f), inner.yMax - ButtonsH, bw, ButtonsH);
                if (Widgets.ButtonText(yes, T("Rimling.UI.Plan.Yes"))) Resolve(true);
                if (Widgets.ButtonText(all, T("Rimling.UI.Plan.All"))) Resolve(true, true);
                TooltipHandler.TipRegion(all, T("Rimling.UI.Plan.AllTip"));
                if (Widgets.ButtonText(no, T("Rimling.UI.Plan.No"))) Resolve(false);
            }
            else
            {
                // Too narrow for 3 buttons side by side: Yes/No on top, the "do all" shortcut gets its own
                // full-width row below so it stays easy to hit.
                float topY = inner.yMax - ButtonsAreaH(inner.width);
                float bw2 = (inner.width - 8f) / 2f;
                var yes = new Rect(inner.x, topY, bw2, ButtonsH);
                var no = new Rect(inner.x + bw2 + 8f, topY, bw2, ButtonsH);
                var all = new Rect(inner.x, inner.yMax - ButtonsH, inner.width, ButtonsH);
                if (Widgets.ButtonText(yes, T("Rimling.UI.Plan.Yes"))) Resolve(true);
                if (Widgets.ButtonText(no, T("Rimling.UI.Plan.No"))) Resolve(false);
                if (Widgets.ButtonText(all, T("Rimling.UI.Plan.All"))) Resolve(true, true);
                TooltipHandler.TipRegion(all, T("Rimling.UI.Plan.AllTip"));
            }
        }

        static void Resolve(bool accept, bool all = false)
        {
            try { PlanBroker.Resolve(accept, all); }
            catch (Exception e) { UiLog.Warn("plan resolve", e); }
            try { RimlingServices.Creature?.React(accept ? CreatureMood.Happy : CreatureMood.Neutral, 1.5f); } catch { }
        }
    }
}
