using System.Text.RegularExpressions;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // Speech bubble next to the creature: rounded dark panel (skin.bubbleTint), light text, max 320 px
    // wide, auto-placed right/left/above so it stays on screen and off the HUD, typewriter reveal at
    // ~45 chars/s. Text measurement happens only inside OnGUI (MeasureIfNeeded).
    public sealed class SpeechBubble
    {
        public const int MaxChars = 260;
        const float CharsPerSecond = 45f;
        const float MaxWidth = 320f;
        const float Pad = 10f;
        const float Gap = 10f;
        const float Tail = 6f;

        static readonly Regex TagRx = new Regex("<[^>]*>", RegexOptions.Compiled);
        static readonly Regex SpacesRx = new Regex("[ \\t]+", RegexOptions.Compiled);
        static readonly Regex BlankLinesRx = new Regex("\\n{3,}", RegexOptions.Compiled);
        // emoji (surrogate pairs), variation selectors and joiners: RimWorld's fonts cannot draw them
        static readonly Regex EmojiRx = new Regex("[\\uD800-\\uDFFF\\uFE0E\\uFE0F\\u200D]", RegexOptions.Compiled);

        string text = "";
        float start, end;
        bool active, isHint, needsMeasure;
        Vector2 size;
        int shownCount = -1;
        string shownText = "";
        int side;                // 1 = right of the creature, -1 = left, 0 = above
        bool hasSide;

        public Rect Panel { get; private set; }
        public Vector2 TailPoint { get; private set; }   // tail base centre on the panel edge (UI space)
        public int Side => side;
        public bool IsHint => active && isHint;
        public bool Active => active;
        public bool Visible => active && !needsMeasure && Panel.width > 0f;
        public bool HiddenByChat { get; private set; }
        public Rect WindowRect => Visible ? RectUtil.Expanded(Panel, Tail * 1.5f + 3f) : default(Rect);   // room for the rotated tail

        public void Show(string raw, float seconds, float now, bool hint = false)
        {
            string t = Sanitize(raw);
            if (t.Length == 0) return;
            if (active && isHint && hint && t == text) return;
            text = t;
            isHint = hint;
            active = true;
            needsMeasure = true;
            shownCount = -1;
            start = now;
            float reveal = hint ? 0.4f : text.Length / CharsPerSecond;
            float dur = seconds > 0f ? seconds : Mathf.Max(4f, text.Length / 14f);
            end = hint ? float.MaxValue : now + Mathf.Max(dur, reveal + 1.5f);
        }

        public void Dismiss() { active = false; isHint = false; Panel = default(Rect); }

        // Measure the current text again (fonts and texts can change after a language switch).
        public void Remeasure() { if (active) needsMeasure = true; }

        public bool Revealing(float now) => active && !isHint && RevealCount(now) < text.Length;

        int RevealCount(float now) => Mathf.Clamp(Mathf.FloorToInt((now - start) * CharsPerSecond) + 1, 0, text.Length);

        public void Tick(float now)
        {
            if (active && now > end) Dismiss();
        }

        // OnGUI only (Text.* needs the GUI styles).
        public void MeasureIfNeeded()
        {
            if (!active || !needsMeasure) return;
            var oldFont = Text.Font;
            bool oldWrap = Text.WordWrap;
            Text.Font = GameFont.Small;
            Text.WordWrap = true;
            float single = Text.CalcSize(text).x;
            float textW = Mathf.Clamp(single + 4f, 36f, MaxWidth - 2f * Pad);
            float textH = Text.CalcHeight(text, textW);
            Text.Font = oldFont;
            Text.WordWrap = oldWrap;
            size = new Vector2(textW + 2f * Pad, Mathf.Max(26f, textH + 2f * Pad - 4f));
            needsMeasure = false;
            hasSide = false;
        }

        // Per frame (Update): place the bubble relative to the creature's body rect. avoid: a rect the bubble must
        // not cover (the choice bubble with the plan/offer buttons), width 0 = none.
        // chat: the open chat window (width 0 = closed). The bubble moves away from it; if it cannot, it is not shown
        // at all (the same text is in the chat), so it never covers the conversation or catches its clicks.
        public void Layout(Rect body, float headTop, float sw, float sh, Rect avoid = default(Rect), Rect chat = default(Rect))
        {
            HiddenByChat = false;
            if (!active || needsMeasure) { Panel = default(Rect); return; }
            float w = size.x, h = size.y;
            float midY = body.y + Mathf.Min(body.height * 0.3f, 60f);
            Rect right = new Rect(body.xMax + Gap, midY - h * 0.5f, w, h);
            Rect left = new Rect(body.xMin - Gap - w, midY - h * 0.5f, w, h);
            Rect above = new Rect(body.center.x - w * 0.5f, Mathf.Min(body.y, headTop) - Gap - h, w, h);
            bool preferRight = body.center.x < sw * 0.5f;

            float bestCost = float.MaxValue;
            int bestSide = 0;
            Rect bestRect = above;
            for (int i = 0; i < 3; i++)
            {
                int sd = i == 0 ? (preferRight ? 1 : -1) : i == 1 ? 0 : (preferRight ? -1 : 1);
                Rect cand = sd == 1 ? right : sd == -1 ? left : above;
                Rect clamped = RectUtil.ClampIntoScreen(cand, sw, sh, 6f);
                float cost = i * 30f;
                if (clamped.Overlaps(RectUtil.Expanded(body, -4f))) cost += 1e6f;
                cost += Vector2.Distance(clamped.position, cand.position) * 2f;
                cost += UiOccupancy.HardOverlapArea(clamped) * 0.05f;
                if (avoid.width > 0f && clamped.Overlaps(avoid)) cost += 1e5f + RectUtil.IntersectionArea(clamped, avoid);
                if (chat.width > 0f && clamped.Overlaps(chat)) cost += 5e4f + RectUtil.IntersectionArea(clamped, chat);
                if (hasSide && sd == side) cost -= 60f;          // hysteresis: don't flicker while walking
                if (cost < bestCost) { bestCost = cost; bestSide = sd; bestRect = clamped; }
            }
            side = bestSide;
            hasSide = true;
            Panel = bestRect;
            if (chat.width > 0f && Panel.Overlaps(chat)) { HiddenByChat = true; Panel = default(Rect); return; }
            if (side == 1) TailPoint = new Vector2(Panel.xMin, Mathf.Clamp(midY, Panel.yMin + 12f, Panel.yMax - 12f));
            else if (side == -1) TailPoint = new Vector2(Panel.xMax, Mathf.Clamp(midY, Panel.yMin + 12f, Panel.yMax - 12f));
            else TailPoint = new Vector2(Mathf.Clamp(body.center.x, Panel.xMin + 14f, Panel.xMax - 14f), Panel.yMax);
        }

        // Draw inside the bubble window (origin = window position).
        public void Draw(Vector2 origin, float now, Color tint)
        {
            if (!Visible) return;
            float alpha = Mathf.Clamp01((now - start) / 0.15f);
            if (end < float.MaxValue) alpha *= Mathf.Clamp01((end - now) / 0.3f);
            Rect panel = new Rect(Panel.x - origin.x, Panel.y - origin.y, Panel.width, Panel.height);
            Vector2 tail = TailPoint - origin;

            Color border = new Color(1f, 1f, 1f, 0.16f * alpha * tint.a);
            Color fill = new Color(tint.r, tint.g, tint.b, tint.a * alpha);

            // tail: a small diamond half-hidden under the panel, pointing at the creature
            CreatureRenderer.DrawDiamond(tail, Tail + 1f, border);
            CreatureRenderer.DrawRounded(RectUtil.Expanded(panel, 1f), border);
            CreatureRenderer.DrawDiamond(tail, Tail, fill);
            CreatureRenderer.DrawRounded(panel, fill);

            string shown = ShownText(now);
            var oldFont = Text.Font;
            var oldAnchor = Text.Anchor;
            bool oldWrap = Text.WordWrap;
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.UpperLeft;
            Text.WordWrap = true;
            Color oldColor = GUI.color;
            GUI.color = new Color(0.96f, 0.95f, 0.9f, alpha);
            Widgets.Label(new Rect(panel.x + Pad, panel.y + Pad - 1f, panel.width - 2f * Pad, panel.height - 2f * Pad + 4f), shown);
            GUI.color = oldColor;
            Text.Font = oldFont;
            Text.Anchor = oldAnchor;
            Text.WordWrap = oldWrap;
        }

        // Full text with the not-yet-revealed part transparent, so line wrapping never jumps.
        string ShownText(float now)
        {
            int n = isHint ? text.Length : RevealCount(now);
            if (n == shownCount) return shownText;
            shownCount = n;
            shownText = n >= text.Length ? text : text.Substring(0, n) + "<color=#00000000>" + text.Substring(n) + "</color>";
            return shownText;
        }

        // Plain, safe text for our bubbles (no rich text, markdown or emoji), cut to MaxChars.
        internal static string Sanitize(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = TagRx.Replace(raw, "");
            s = s.Replace("\r", "").Replace("**", "").Replace("__", "").Replace("`", "");
            s = s.Replace('<', '‹').Replace('>', '›');     // keep rich text safe
            s = EmojiRx.Replace(s, "");
            s = SpacesRx.Replace(s, " ");
            s = BlankLinesRx.Replace(s, "\n\n");
            s = s.Trim();
            if (s.Length > MaxChars)
            {
                int cut = s.LastIndexOf(' ', MaxChars - 2);
                if (cut < MaxChars * 0.6f) cut = MaxChars - 1;
                s = s.Substring(0, cut).TrimEnd(' ', ',', ';', ':', '-', '\n') + "…";
            }
            return s;
        }
    }
}
