using System;
using System.Collections.Generic;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // Scrollable chat transcript: player bubbles right, Rimling bubbles left, system/action/error lines
    // compact and colored. Heights are cached and only re-measured when entries or width change.
    public sealed class ChatTranscriptDrawer
    {
        const float Pad = 8f;
        const float BubbleGap = 6f;
        const float LineGap = 3f;
        const float UndoW = 84f;

        static readonly Color UserBg = new Color(0.20f, 0.31f, 0.44f, 0.95f);
        static readonly Color BotBg = new Color(0.21f, 0.21f, 0.24f, 0.95f);
        static readonly Color SystemCol = new Color(0.66f, 0.66f, 0.68f);
        static readonly Color ActionCol = new Color(0.62f, 0.85f, 1f);
        static readonly Color ErrorCol = new Color(1f, 0.5f, 0.45f);
        static readonly Color PlanCol = new Color(1f, 0.86f, 0.45f);

        Vector2 scroll;
        readonly List<float> heights = new List<float>();
        readonly List<float> widths = new List<float>();
        readonly List<string> shown = new List<string>();       // display-safe text per entry (built when measuring)
        readonly List<ChatEntry> measured = new List<ChatEntry>(); // the entries the lists above belong to
        float total;
        int lastCount = -1;
        float lastWidth = -1f;
        float lastOutHeight = -1f;
        string lastFirstText;
        ChatEntry lastFirst, lastLast;
        bool dirty = true;
        bool scrollToBottom = true;

        public void MarkDirty() { dirty = true; }
        public void ScrollToBottom() { scrollToBottom = true; }

        static bool IsBubble(ChatEntry e) => e != null && (e.Role == "user" || e.Role == "assistant");

        void Measure(IReadOnlyList<ChatEntry> entries, float width)
        {
            heights.Clear(); widths.Clear(); shown.Clear(); measured.Clear(); total = 0f;
            float maxBubble = Mathf.Max(120f, width * 0.82f);
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                // Model replies, tool results (pawn/colony names) and typed text must not act as Unity markup.
                string text = SafeText(e?.Text ?? "");
                shown.Add(text);
                measured.Add(e);
                float h, w;
                if (IsBubble(e))
                {
                    Text.Font = GameFont.Small;
                    float natural = Text.CalcSize(text).x + Pad * 2f + 2f;
                    w = Mathf.Clamp(natural, 40f, maxBubble);
                    h = Text.CalcHeight(text, w - Pad * 2f) + Pad * 2f;
                    h += BubbleGap;
                }
                else
                {
                    Text.Font = GameFont.Tiny;
                    w = width - (HasUndoSlot(e) ? UndoW + 6f : 0f) - 8f;
                    h = Text.CalcHeight(text, w) + LineGap;
                    if (HasUndoSlot(e)) h = Mathf.Max(h, 24f);
                    Text.Font = GameFont.Small;
                }
                heights.Add(h); widths.Add(w);
                total += h;
            }
            Text.Font = GameFont.Small;
        }

        static bool HasUndoSlot(ChatEntry e) => e != null && e.ActionLogId >= 0;

        public void Draw(Rect outRect, IReadOnlyList<ChatEntry> entries, Action<string> status)
        {
            int n = entries?.Count ?? 0;
            float innerW = outRect.width - 16f;
            ChatEntry first = n > 0 ? entries[0] : null, last = n > 0 ? entries[n - 1] : null;
            string firstText = first?.Text;
            if (n != lastCount || Mathf.Abs(innerW - lastWidth) > 0.5f || dirty || !ReferenceEquals(firstText, lastFirstText)
                || !ReferenceEquals(first, lastFirst) || !ReferenceEquals(last, lastLast))
            {
                // Was the player looking at the newest messages before this change? (measured with the old sizes)
                float oldViewH = Mathf.Max(total + 4f, lastOutHeight - 2f);
                bool wasAtBottom = lastOutHeight < 0f || scroll.y >= oldViewH - lastOutHeight - 4f;
                // A new last message (also once the conversation is full and old messages drop off the front)
                // scrolls down, as does any change while the player was already at the bottom.
                if (n > lastCount || (last != null && !ReferenceEquals(last, lastLast)) || wasAtBottom) scrollToBottom = true;
                float removedAbove = 0f;
                if (!scrollToBottom && first != null && !ReferenceEquals(first, lastFirst))
                {
                    // Old messages dropped off the top while the player reads further up: keep the view steady.
                    int k = measured.IndexOf(first);
                    for (int i = 0; i < k && i < heights.Count; i++) removedAbove += heights[i];
                }
                if (n > 0) Measure(entries, innerW);
                else { heights.Clear(); widths.Clear(); shown.Clear(); measured.Clear(); total = 0f; }
                if (removedAbove > 0f) scroll.y = Mathf.Max(0f, scroll.y - removedAbove);
                lastCount = n; lastWidth = innerW; lastFirstText = firstText; lastFirst = first; lastLast = last; dirty = false;
            }
            else if (lastOutHeight > 0f && Mathf.Abs(outRect.height - lastOutHeight) > 0.5f)
            {
                // The visible area changed (plan card, busy row, window resize): stay at the newest message.
                float viewH = Mathf.Max(total + 4f, lastOutHeight - 2f);
                if (scroll.y >= viewH - lastOutHeight - 4f) scrollToBottom = true;
            }
            lastOutHeight = outRect.height;

            if (n == 0)
            {
                GUI.color = Grey;
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(outRect.ContractedBy(20f), T("Rimling.UI.Chat.EmptyTranscript"));
                Text.Anchor = TextAnchor.UpperLeft;
                GUI.color = Color.white;
                return;
            }

            var view = new Rect(0f, 0f, innerW, Mathf.Max(total + 4f, outRect.height - 2f));
            if (scrollToBottom)
            {
                scroll.y = Mathf.Max(0f, view.height - outRect.height);
                scrollToBottom = false;
            }
            Widgets.BeginScrollView(outRect, ref scroll, view);
            try
            {
                float y = 2f;
                for (int i = 0; i < n && i < heights.Count; i++)
                {
                    float h = heights[i];
                    if (y + h >= scroll.y - 20f && y <= scroll.y + outRect.height + 20f)
                        DrawEntry(entries[i], shown[i], new Rect(0f, y, innerW, h), widths[i], status);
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

        void DrawEntry(ChatEntry e, string text, Rect row, float w, Action<string> status)
        {
            if (e == null) return;
            if (IsBubble(e))
            {
                bool user = e.Role == "user";
                float bh = row.height - BubbleGap;
                var bubble = new Rect(user ? row.xMax - w - 2f : row.x + 2f, row.y, w, bh);
                Widgets.DrawBoxSolid(bubble, user ? UserBg : BotBg);
                Text.Font = GameFont.Small;
                GUI.color = Color.white;
                Widgets.Label(bubble.ContractedBy(Pad), text);
                // The tooltip text is only built while the mouse is over the bubble (not for every row and event).
                if (!user && (e.CostUsd > 0 || !string.IsNullOrEmpty(e.Detail)) && Mouse.IsOver(bubble))
                    TooltipHandler.TipRegion(bubble, BubbleTip(e));
                HandleCopyMenu(bubble, e.Text);
                return;
            }

            Color c;
            switch (e.Role)
            {
                case "action": c = ActionCol; break;
                case "error": c = ErrorCol; break;
                case "plan": c = PlanCol; break;
                default: c = SystemCol; break;
            }
            Text.Font = GameFont.Tiny;
            GUI.color = c;
            var tr = new Rect(row.x + 4f, row.y, w, row.height - LineGap);
            Widgets.Label(tr, text);
            GUI.color = Color.white;
            if (!string.IsNullOrEmpty(e.Detail) && Mouse.IsOver(tr)) TooltipHandler.TipRegion(tr, SafeText(e.Detail));
            HandleCopyMenu(tr, e.Text);
            if (HasUndoSlot(e))
            {
                var entry = ActionLog.Get(e.ActionLogId);
                var br = new Rect(row.xMax - UndoW, row.y, UndoW, 22f);
                if (entry != null && entry.CanUndo)
                {
                    TooltipHandler.TipRegion(br, string.IsNullOrEmpty(entry.UndoLabel) ? T("Rimling.UI.Actions.UndoTip") : entry.UndoLabel);
                    if (Widgets.ButtonText(br, T("Rimling.UI.Actions.Undo"))) ActionLogDrawer.DoUndo(entry, status);
                }
                else if (entry != null && entry.Undone)
                {
                    GUI.color = DimGrey;
                    Text.Anchor = TextAnchor.MiddleCenter;
                    Widgets.Label(br, T("Rimling.UI.Actions.Undone"));
                    Text.Anchor = TextAnchor.UpperLeft;
                    GUI.color = Color.white;
                }
            }
            Text.Font = GameFont.Small;
        }

        static string BubbleTip(ChatEntry e)
        {
            string tip = "";
            if (!string.IsNullOrEmpty(e.Detail)) tip = SafeText(e.Detail);
            if (e.CostUsd > 0) tip += (tip.Length > 0 ? "\n" : "") + T("Rimling.UI.Chat.ReplyCost", FormatUsd(e.CostUsd));
            return tip;
        }

        static void HandleCopyMenu(Rect r, string text)
        {
            var ev = Event.current;
            if (ev.type == EventType.MouseDown && ev.button == 1 && r.Contains(ev.mousePosition) && !string.IsNullOrEmpty(text))
            {
                ev.Use();
                var copy = text;
                Find.WindowStack.Add(new FloatMenu(new List<FloatMenuOption>
                {
                    new FloatMenuOption(T("Rimling.UI.Chat.CopyText"), () => { try { GUIUtility.systemCopyBuffer = copy; } catch { } })
                }));
            }
        }
    }
}
