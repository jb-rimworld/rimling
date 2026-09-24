using System;
using System.Collections.Generic;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // "What Rimling did": every change Rimling made this session, newest first, with Undo buttons.
    public sealed class ActionLogDrawer
    {
        const float UndoW = 92f;
        Vector2 scroll;
        readonly List<float> heights = new List<float>();
        int lastCount = -1;
        int lastTopId = -1;
        float lastWidth = -1f;
        bool dirty = true;

        public void MarkDirty() { dirty = true; }

        // After a language switch: drop texts built with the old language and re-measure.
        public void ClearTextCache() { changesCache.Clear(); summaryCache.Clear(); metaCache.Clear(); dirty = true; }

        static string CallerText(ToolCaller c)
        {
            switch (c)
            {
                case ToolCaller.Mcp: return T("Rimling.UI.Actions.ByMcp");
                case ToolCaller.Autopilot: return T("Rimling.UI.Actions.ByAutopilot");
                case ToolCaller.Schedule: return T("Rimling.UI.Actions.BySchedule");
                case ToolCaller.User: return T("Rimling.UI.Actions.ByYou");
                default: return T("Rimling.UI.Actions.ByRimling");
            }
        }

        readonly Dictionary<int, string> changesCache = new Dictionary<int, string>();
        readonly Dictionary<int, string> summaryCache = new Dictionary<int, string>();
        // "5 minutes ago · by Rimling · tool" per entry, rebuilt at most once a second (the time part changes).
        readonly Dictionary<int, KeyValuePair<float, string>> metaCache = new Dictionary<int, KeyValuePair<float, string>>();

        string ChangesText(ActionEntry e)
        {
            if (changesCache.TryGetValue(e.Id, out var cached)) return cached;
            var built = BuildChanges(e);
            changesCache[e.Id] = built;
            return built;
        }

        // Tool results carry pawn/colony names and model text: shown without Unity markup.
        string SummaryText(ActionEntry e)
        {
            if (summaryCache.TryGetValue(e.Id, out var cached)) return cached;
            var built = SafeText(string.IsNullOrEmpty(e.Summary) ? e.Tool : e.Summary);
            summaryCache[e.Id] = built;
            return built;
        }

        string MetaText(ActionEntry e)
        {
            float now = Time.realtimeSinceStartup;
            if (metaCache.TryGetValue(e.Id, out var m) && now < m.Key) return m.Value;
            string line = Ago(e.RealTime) + "  ·  " + CallerText(ActionAttribution.Of(e)) + "  ·  " + e.Tool;
            metaCache[e.Id] = new KeyValuePair<float, string>(now + 1f, line);
            return line;
        }

        static string BuildChanges(ActionEntry e)
        {
            if (e.Changes == null || e.Changes.Count == 0) return null;
            int n = Math.Min(e.Changes.Count, 12);
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < n; i++) { if (i > 0) sb.Append('\n'); sb.Append("- ").Append(SafeText(e.Changes[i])); }
            if (e.Changes.Count > n) sb.Append('\n').Append(T("Rimling.UI.Actions.More", e.Changes.Count - n));
            return sb.ToString();
        }

        float MeasureOne(ActionEntry e, float width)
        {
            float tw = width - UndoW - 20f;
            Text.Font = GameFont.Small;
            float h = 6f + Text.CalcHeight(SummaryText(e), tw);
            Text.Font = GameFont.Tiny;
            h += 16f;   // time/caller line
            var ch = ChangesText(e);
            if (ch != null) h += Text.CalcHeight(ch, tw) + 2f;
            Text.Font = GameFont.Small;
            return Mathf.Max(h + 8f, 44f);
        }

        public void Draw(Rect outRect, Action<string> status)
        {
            var list = ActionLog.Entries;
            int n = list.Count;
            if (n == 0)
            {
                GUI.color = Grey;
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(outRect.ContractedBy(20f), T("Rimling.UI.Actions.Empty"));
                Text.Anchor = TextAnchor.UpperLeft;
                GUI.color = Color.white;
                return;
            }
            float innerW = outRect.width - 16f;
            int topId = list[n - 1].Id;
            if (dirty || n != lastCount || topId != lastTopId || Mathf.Abs(innerW - lastWidth) > 0.5f)
            {
                heights.Clear();
                if (changesCache.Count > 400) { changesCache.Clear(); summaryCache.Clear(); metaCache.Clear(); }
                for (int i = n - 1; i >= 0; i--) heights.Add(MeasureOne(list[i], innerW));
                lastCount = n; lastTopId = topId; lastWidth = innerW; dirty = false;
            }
            float total = 0f;
            for (int i = 0; i < heights.Count; i++) total += heights[i];

            var view = new Rect(0f, 0f, innerW, Mathf.Max(total, outRect.height - 2f));
            Widgets.BeginScrollView(outRect, ref scroll, view);
            try
            {
                float y = 0f;
                for (int k = 0; k < heights.Count; k++)
                {
                    int i = n - 1 - k;
                    if (i < 0 || i >= list.Count) break;
                    float h = heights[k];
                    if (y + h >= scroll.y && y <= scroll.y + outRect.height)
                        DrawOne(list[i], new Rect(0f, y, innerW, h), k, status);
                    y += h;
                }
            }
            finally
            {
                Widgets.EndScrollView();
                Text.Font = GameFont.Small;
                GUI.color = Color.white;
            }
        }

        void DrawOne(ActionEntry e, Rect r, int index, Action<string> status)
        {
            var box = new Rect(r.x, r.y + 2f, r.width, r.height - 4f);
            if (index % 2 == 0) Widgets.DrawLightHighlight(box);
            Widgets.DrawBoxSolid(new Rect(box.x, box.y, 4f, box.height), TierColor(e.Tier) * (e.Tier == ToolTier.Observe || e.Tier == ToolTier.Help ? new Color(0.6f, 0.75f, 0.9f) : Color.white));
            float tw = r.width - UndoW - 20f;
            float y = box.y + 3f;
            Text.Font = GameFont.Small;
            GUI.color = e.Undone ? DimGrey : TierColor(e.Tier);
            string summary = SummaryText(e);
            float sh = Text.CalcHeight(summary, tw);
            Widgets.Label(new Rect(box.x + 10f, y, tw, sh), summary);
            y += sh;
            Text.Font = GameFont.Tiny;
            GUI.color = Grey;
            Widgets.Label(new Rect(box.x + 10f, y, tw, 16f), MetaText(e));
            y += 16f;
            var ch = ChangesText(e);
            if (ch != null)
            {
                GUI.color = e.Undone ? DimGrey : new Color(0.85f, 0.85f, 0.85f);
                float chh = Text.CalcHeight(ch, tw);
                Widgets.Label(new Rect(box.x + 10f, y, tw, chh), ch);
            }
            GUI.color = Color.white;
            Text.Font = GameFont.Small;

            var br = new Rect(box.xMax - UndoW - 4f, box.y + 6f, UndoW, 26f);
            if (e.CanUndo)
            {
                TooltipHandler.TipRegion(br, string.IsNullOrEmpty(e.UndoLabel) ? T("Rimling.UI.Actions.UndoTip") : e.UndoLabel);
                if (Widgets.ButtonText(br, T("Rimling.UI.Actions.Undo"))) DoUndo(e, status);
            }
            else if (e.Undone)
            {
                GUI.color = DimGrey;
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(br, T("Rimling.UI.Actions.Undone"));
                Text.Anchor = TextAnchor.UpperLeft;
                GUI.color = Color.white;
            }
        }

        // MAIN THREAD (called from OnGUI).
        public static void DoUndo(ActionEntry e, Action<string> status)
        {
            if (e == null) return;
            bool ok;
            string msg;
            try { ok = ActionLog.UndoEntry(e.Id, out msg); }
            catch (Exception ex) { ok = false; msg = ex.Message; UiLog.Warn("undo", ex); }
            string summary = SafeText(string.IsNullOrEmpty(e.Summary) ? e.Tool : e.Summary);
            status?.Invoke(ok ? T("Rimling.UI.Actions.UndoOk", summary) : T("Rimling.UI.Actions.UndoFail", SafeText(msg ?? "?")));
            try
            {
                if (ok) RimlingServices.Creature?.Emote("sparkle", 2f);
                else RimlingServices.Creature?.React(CreatureMood.Sad, 2f);
            }
            catch { }
        }
    }
}
