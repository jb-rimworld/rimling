using System;
using System.Collections.Generic;
using System.Text;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    public enum ChoiceKind { None, Plan, Offer }
    public enum ChoiceButton { None, Yes, No, Trust, Text }

    // An open offer from ICreatureService.ShowOffer.
    internal sealed class CreatureOffer
    {
        public string Text, YesLabel, NoLabel;
        public Action OnYes, OnNo;
        public float Seconds;       // time on screen before it expires (then onNo runs)
        public float ShownFor;      // accumulated time on screen
        public float Created;       // real time; hard limit Created + Seconds + 120 s, even if it never got on screen
    }

    // Bubble with buttons next to the creature: the pending plan (PlanBroker.Current: "Do it / Not now /
    // Allow all X min") or an offer (ShowOffer: two buttons + timeout). It lives in its own Super-layer window
    // (Window_RimlingChoice), so the player can answer even while a page or dialog covers the chat. A plan
    // always wins over an offer; the offer waits (its timer paused) until the plan is answered.
    // Texts are measured in OnGUI only (MeasureIfNeeded), placed in Update (Layout). MAIN THREAD.
    public sealed class ChoiceBubble
    {
        const float Pad = 10f;
        const float Gap = 6f;              // distance from the creature's resting footprint
        const float Tail = 6f;
        const float PlanWidth = 300f;
        const float OfferMinWidth = 220f, OfferMaxWidth = 320f;
        const float ButtonH = 26f, ButtonGap = 6f, TimerH = 3f;
        const int MaxPlanLines = 3;
        const int MaxLineChars = 80;       // per step in the bubble (the tooltip shows it in full)
        const int MaxTipLines = 15;
        const int MaxLabelChars = 40;
        const float OfferHardExtra = 120f;

        static readonly Color YesFill = new Color(0.2f, 0.5f, 0.27f, 0.97f);
        static readonly Color NoFill = new Color(0.3f, 0.3f, 0.33f, 0.97f);
        static readonly Color TrustFill = new Color(0.58f, 0.42f, 0.12f, 0.97f);
        static readonly Color PlanBorder = new Color(1f, 0.86f, 0.45f, 0.8f);
        static readonly Color OfferBorder = new Color(0.62f, 0.86f, 1f, 0.6f);
        static readonly Color TitleColor = new Color(1f, 0.86f, 0.45f);
        static readonly Color TextColor = new Color(0.96f, 0.95f, 0.9f);
        static readonly Color GreyColor = new Color(0.76f, 0.76f, 0.74f);

        struct Btn
        {
            public ChoiceButton Kind;
            public string Label;
            public Color Fill;
            public Rect Local;       // relative to the panel's top-left corner
        }

        CreatureOffer offer;
        readonly List<Btn> buttons = new List<Btn>(3);

        // what the current content was built from
        PendingPlan builtPlan;
        int builtCalls = -1, builtTrust = -1;
        CreatureOffer builtOffer;
        LoadedLanguage builtLang;

        string title, summary, text, more, trustTip, textTip;
        bool textSmall;              // offer text: GameFont.Small; plan lines: Tiny
        Rect titleLocal, summaryLocal, textLocal, moreLocal, timerLocal;
        float buttonsTop;
        float appearAt;
        bool needsMeasure;
        Vector2 size;
        int side;                    // 1 = right of the creature, -1 = left, 0 = above
        bool hasSide;

        public ChoiceKind Kind { get; private set; }
        public bool Active => Kind != ChoiceKind.None;
        public bool HasOffer => offer != null;
        public Rect Panel { get; private set; }
        public Vector2 TailPoint { get; private set; }
        public bool Visible => Active && !needsMeasure && Panel.width > 0f;

        // Panel + the tail on the creature's side (kept tight: the window takes every click inside its rect).
        public Rect WindowRect
        {
            get
            {
                if (!Visible) return default(Rect);
                float t = Tail * 1.5f + 1f;
                return RectUtil.Union(RectUtil.Expanded(Panel, 2f), new Rect(TailPoint.x - t, TailPoint.y - t, 2f * t, 2f * t));
            }
        }

        // 1..0 while an offer is shown, else 1.
        public float OfferTimeLeft01
            => Kind == ChoiceKind.Offer && offer != null && offer.Seconds > 0f ? Mathf.Clamp01(1f - offer.ShownFor / offer.Seconds) : 1f;

        // ---------------- offers ----------------
        internal void SetOffer(CreatureOffer o) { offer = o; }

        // Removes the open offer (no callbacks) and returns it.
        internal CreatureOffer TakeOffer()
        {
            var o = offer;
            offer = null;
            return o;
        }

        // Per frame: counts on-screen time; returns the offer when it just expired (the caller runs its onNo).
        internal CreatureOffer TickOffer(float now, float dt, bool onScreen)
        {
            if (offer == null) return null;
            if (onScreen && Kind == ChoiceKind.Offer && ReferenceEquals(builtOffer, offer)) offer.ShownFor += dt;
            if (offer.ShownFor >= offer.Seconds || now - offer.Created > offer.Seconds + OfferHardExtra) return TakeOffer();
            return null;
        }

        // ---------------- content ----------------
        // Per frame: picks what to show (pending plan > offer > nothing) and rebuilds the texts when it changed.
        public void Refresh(float now)
        {
            var lang = LanguageDatabase.activeLanguage;
            var p = PlanBroker.Current;
            int calls = CallCount(p);
            if (p != null && p.Decision == null && calls > 0)
            {
                int trust = TrustMinutes();
                bool fresh = Kind != ChoiceKind.Plan || !ReferenceEquals(p, builtPlan);
                if (fresh) appearAt = now;
                if (fresh || calls != builtCalls || trust != builtTrust || !ReferenceEquals(lang, builtLang))
                    BuildPlan(p, calls, trust, lang);
                return;
            }
            if (offer != null)
            {
                bool fresh = Kind != ChoiceKind.Offer || !ReferenceEquals(offer, builtOffer);
                if (fresh) appearAt = now;
                if (fresh || !ReferenceEquals(lang, builtLang)) BuildOffer(offer, lang);
                return;
            }
            if (Kind != ChoiceKind.None) Clear();
        }

        public void Clear()
        {
            Kind = ChoiceKind.None;
            builtPlan = null;
            builtOffer = null;
            builtCalls = -1;
            buttons.Clear();
            Panel = default(Rect);
            hasSide = false;
            needsMeasure = false;
        }

        // Measure again (fonts and texts can change after a language switch).
        public void Remeasure() { if (Active) needsMeasure = true; }

        static int CallCount(PendingPlan p)
        {
            try { return p?.Calls?.Count ?? 0; } catch { return 0; }
        }

        static int TrustMinutes()
        {
            var s = RimlingMod.Settings;
            return s != null ? s.TrustMinutesClamped : 5;
        }

        void BuildPlan(PendingPlan p, int calls, int trust, LoadedLanguage lang)
        {
            Kind = ChoiceKind.Plan;
            builtPlan = p;
            builtCalls = calls;
            builtTrust = trust;
            builtLang = lang;
            builtOffer = null;

            // Holds for an outside program (MCP client without a Rimling turn) must not appear under Rimling's name.
            bool foreign = p.Caller == ToolCaller.Mcp && p.Turn == null;
            title = (p.IsOffer ? "Rimling.Creature.PlanAskOffer" : foreign ? "Rimling.Creature.PlanAskForeign" : "Rimling.Creature.PlanAsk").Translate();
            summary = OneLine(p.Summary, 100);

            var lines = new List<string>();
            foreach (var c in PlanBroker.SnapshotCalls()) AddLines(lines, c);
            int shown = Math.Min(MaxPlanLines, lines.Count);
            var sb = new StringBuilder();
            for (int i = 0; i < shown; i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append("- ").Append(Cut(lines[i], MaxLineChars));
            }
            text = sb.ToString();
            more = lines.Count > shown ? "Rimling.Creature.PlanMore".Translate(lines.Count - shown).ToString() : null;
            textSmall = false;
            // tooltip over the text: the steps in full (up to MaxTipLines) + where to see everything
            sb.Length = 0;
            string fullSummary = OneLine(p.Summary, SpeechBubble.MaxChars);
            if (fullSummary.Length > summary.Length) sb.Append(fullSummary).Append("\n\n");   // it was cut above
            int tipLines = Math.Min(MaxTipLines, lines.Count);
            for (int i = 0; i < tipLines; i++) sb.Append("- ").Append(lines[i]).Append('\n');
            if (lines.Count > tipLines) sb.Append("Rimling.Creature.PlanMore".Translate(lines.Count - tipLines).ToString()).Append('\n');
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("Rimling.Creature.PlanTextTip".Translate().ToString());
            textTip = sb.ToString();

            buttons.Clear();
            AddButton(ChoiceButton.Yes, "Rimling.Creature.PlanYes".Translate(), YesFill);
            AddButton(ChoiceButton.No, "Rimling.Creature.PlanNo".Translate(), NoFill);
            trustTip = null;
            // Only for cards of Rimling's own brain: never for an outside program's hold or an offer (pact).
            if (PlanBroker.CanGrantTrust(p))
            {
                AddButton(ChoiceButton.Trust, "Rimling.Creature.PlanTrust".Translate(trust), TrustFill);
                trustTip = "Rimling.Creature.PlanTrustTip".Translate(trust);
            }
            needsMeasure = true;
        }

        void BuildOffer(CreatureOffer o, LoadedLanguage lang)
        {
            Kind = ChoiceKind.Offer;
            builtOffer = o;
            builtPlan = null;
            builtCalls = -1;
            builtLang = lang;
            title = null;
            summary = null;
            more = null;
            text = o.Text;
            textSmall = true;
            textTip = null;
            trustTip = null;
            buttons.Clear();
            AddButton(ChoiceButton.Yes, Label(o.YesLabel, "Rimling.Creature.OfferYes"), YesFill);
            AddButton(ChoiceButton.No, Label(o.NoLabel, "Rimling.Creature.OfferNo"), NoFill);
            needsMeasure = true;
        }

        void AddButton(ChoiceButton kind, string label, Color fill)
            => buttons.Add(new Btn { Kind = kind, Label = label, Fill = fill });

        static string Label(string given, string fallbackKey)
        {
            string s = Cut(OneLine(given, MaxLabelChars), MaxLabelChars);
            return s.Length > 0 ? s : fallbackKey.Translate().ToString();
        }

        // One line per plan step: the batch tool lists one step per preview line, other tools get one line each
        // (their own line breaks joined). Model-written text is made safe (no rich text); cut for display later.
        static void AddLines(List<string> lines, PlannedCall c)
        {
            if (c == null) return;
            string raw = string.IsNullOrEmpty(c.Preview) ? c.Tool ?? "?" : c.Preview;
            string[] parts = raw.Replace("\r", "").Split('\n');
            bool batch = c.Tool == "apply_actions";
            string joined = null;
            foreach (var part in parts)
            {
                string t = SpeechBubble.Sanitize(part.Replace('\t', ' '));
                if (t.StartsWith("- ") || t.StartsWith("• ")) t = t.Substring(2).TrimStart();
                if (t.Length == 0) continue;
                if (batch) lines.Add(t);
                else joined = joined == null ? t : joined + " " + t;
            }
            if (!batch) lines.Add(Cut(joined ?? SpeechBubble.Sanitize(c.Tool ?? "?"), SpeechBubble.MaxChars));
        }

        static string OneLine(string raw, int max)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            return Cut(SpeechBubble.Sanitize(raw).Replace('\n', ' '), max);
        }

        static string Cut(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Trim();
            return s.Length <= max ? s : s.Substring(0, max - 1).TrimEnd() + "…";
        }

        // ---------------- measuring (OnGUI only: Text.* needs the GUI styles) ----------------
        public void MeasureIfNeeded()
        {
            if (!Active || !needsMeasure) return;
            var oldFont = Text.Font;
            bool oldWrap = Text.WordWrap;
            Text.WordWrap = true;
            try
            {
                float w;
                if (Kind == ChoiceKind.Plan) w = PlanWidth;
                else
                {
                    Text.Font = GameFont.Small;
                    w = Mathf.Clamp(Text.CalcSize(text ?? "").x + 2f * Pad + 4f, OfferMinWidth, OfferMaxWidth);
                }
                w = Mathf.Min(w, Mathf.Max(160f, Verse.UI.screenWidth - 16f));
                float inner = w - 2f * Pad;
                float y = Pad - 2f;

                titleLocal = summaryLocal = textLocal = moreLocal = timerLocal = default(Rect);
                if (!string.IsNullOrEmpty(title))
                {
                    Text.Font = GameFont.Small;
                    float h = Text.CalcHeight(title, inner);
                    titleLocal = new Rect(Pad, y, inner, h);
                    y += h + 1f;
                }
                if (!string.IsNullOrEmpty(summary))
                {
                    Text.Font = GameFont.Tiny;
                    float h = Text.CalcHeight(summary, inner);
                    summaryLocal = new Rect(Pad, y, inner, h);
                    y += h + 2f;
                }
                if (!string.IsNullOrEmpty(text))
                {
                    Text.Font = textSmall ? GameFont.Small : GameFont.Tiny;
                    float h = Text.CalcHeight(text, inner);
                    textLocal = new Rect(Pad, y, inner, h);
                    y += h + 1f;
                }
                if (!string.IsNullOrEmpty(more))
                {
                    Text.Font = GameFont.Tiny;
                    float h = Text.CalcHeight(more, inner);
                    moreLocal = new Rect(Pad, y, inner, h);
                    y += h;
                }
                y += 6f;
                buttonsTop = y;
                y = LayoutButtons(y, inner);
                if (Kind == ChoiceKind.Offer)
                {
                    y += 6f;
                    timerLocal = new Rect(Pad, y, inner, TimerH);
                    y += TimerH;
                }
                size = new Vector2(w, y + Pad - 2f);
            }
            finally
            {
                Text.Font = oldFont;
                Text.WordWrap = oldWrap;
            }
            needsMeasure = false;
            hasSide = false;
        }

        // All buttons in one row when they fit; otherwise Yes/No side by side and the rest full width below.
        float LayoutButtons(float y, float inner)
        {
            int n = buttons.Count;
            if (n == 0) return y - 6f;
            Text.Font = GameFont.Small;
            var need = new float[n];
            float sum = 0f;
            for (int i = 0; i < n; i++)
            {
                need[i] = Text.CalcSize(buttons[i].Label ?? "").x + 18f;
                sum += need[i];
            }
            float gaps = (n - 1) * ButtonGap;
            if (sum + gaps <= inner)
            {
                float extra = (inner - sum - gaps) / n, x = Pad;
                for (int i = 0; i < n; i++)
                {
                    SetButtonRect(i, new Rect(x, y, need[i] + extra, ButtonH));
                    x += need[i] + extra + ButtonGap;
                }
                return y + ButtonH;
            }
            int start = 0;
            if (n >= 2 && need[0] + need[1] + ButtonGap <= inner)
            {
                float half = (inner - ButtonGap) * 0.5f;
                SetButtonRect(0, new Rect(Pad, y, half, ButtonH));
                SetButtonRect(1, new Rect(Pad + half + ButtonGap, y, half, ButtonH));
                y += ButtonH + ButtonGap;
                start = 2;
            }
            for (int i = start; i < n; i++)
            {
                SetButtonRect(i, new Rect(Pad, y, inner, ButtonH));
                y += ButtonH + ButtonGap;
            }
            return y - ButtonGap;   // no gap after the last row
        }

        void SetButtonRect(int i, Rect r)
        {
            var b = buttons[i];
            b.Local = r;
            buttons[i] = b;
        }

        // ---------------- placement (per frame, Update) ----------------
        // footprint: the creature's resting window extent (emotes, chip, shadow); body: the resting body rect.
        // Anchored to the resting pose (not the animated one), so the buttons never bob under the mouse.
        public void Layout(Rect footprint, Rect body, float sw, float sh)
        {
            if (!Active || needsMeasure) { Panel = default(Rect); return; }
            float w = size.x, h = size.y;
            float midY = body.y + Mathf.Min(body.height * 0.3f, 60f);
            Rect right = new Rect(footprint.xMax + Gap, midY - h * 0.5f, w, h);
            Rect left = new Rect(footprint.xMin - Gap - w, midY - h * 0.5f, w, h);
            Rect above = new Rect(body.center.x - w * 0.5f, footprint.yMin - Gap - h, w, h);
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
                if (hasSide && sd == side) cost -= 60f;          // hysteresis: don't flip sides while walking
                if (cost < bestCost) { bestCost = cost; bestSide = sd; bestRect = clamped; }
            }
            side = bestSide;
            hasSide = true;
            Panel = bestRect;
            if (side == 1) TailPoint = new Vector2(Panel.xMin, Mathf.Clamp(midY, Panel.yMin + 14f, Panel.yMax - 14f));
            else if (side == -1) TailPoint = new Vector2(Panel.xMax, Mathf.Clamp(midY, Panel.yMin + 14f, Panel.yMax - 14f));
            else TailPoint = new Vector2(Mathf.Clamp(body.center.x, Panel.xMin + 16f, Panel.xMax - 16f), Panel.yMax);
        }

        // ---------------- drawing + input (inside Window_RimlingChoice; origin = window position) ----------------
        // Returns the button the player clicked this event (Text = the plan text, which opens the chat).
        public ChoiceButton DoGUI(Vector2 origin, float now, Color tint)
        {
            if (!Visible) return ChoiceButton.None;
            var ev = Event.current;
            Rect panel = new Rect(Panel.x - origin.x, Panel.y - origin.y, Panel.width, Panel.height);
            float alpha = Mathf.Clamp01((now - appearAt) / 0.15f);
            bool repaint = ev.type == EventType.Repaint;
            if (repaint) DrawPanel(panel, TailPoint - origin, tint, alpha);

            ChoiceButton clicked = ChoiceButton.None;
            var oldFont = Text.Font;
            var oldAnchor = Text.Anchor;
            try
            {
                for (int i = 0; i < buttons.Count; i++)
                {
                    var b = buttons[i];
                    Rect r = new Rect(panel.x + b.Local.x, panel.y + b.Local.y, b.Local.width, b.Local.height);
                    if (repaint) DrawButton(r, b, alpha);
                    if (Widgets.ButtonInvisible(r)) clicked = b.Kind;
                    if (b.Kind == ChoiceButton.Trust && trustTip != null) TooltipHandler.TipRegion(r, trustTip);
                }
                if (Kind == ChoiceKind.Plan && clicked == ChoiceButton.None)
                {
                    // the text above the buttons: click = see the whole plan in the chat
                    Rect textArea = new Rect(panel.x, panel.y, panel.width, Mathf.Max(0f, buttonsTop - 3f));
                    if (textTip != null) TooltipHandler.TipRegion(textArea, textTip);
                    if (Widgets.ButtonInvisible(textArea, false)) clicked = ChoiceButton.Text;
                }
            }
            finally
            {
                Text.Font = oldFont;
                Text.Anchor = oldAnchor;
            }
            return clicked;
        }

        void DrawPanel(Rect panel, Vector2 tail, Color tint, float alpha)
        {
            Color b = Kind == ChoiceKind.Plan ? PlanBorder : OfferBorder;
            Color border = new Color(b.r, b.g, b.b, b.a * alpha);
            Color fill = new Color(tint.r, tint.g, tint.b, Mathf.Max(0.9f, tint.a) * alpha);
            CreatureRenderer.DrawDiamond(tail, Tail + 1f, border);
            CreatureRenderer.DrawRounded(RectUtil.Expanded(panel, 1f), border);
            CreatureRenderer.DrawDiamond(tail, Tail, fill);
            CreatureRenderer.DrawRounded(panel, fill);

            var oldFont = Text.Font;
            var oldAnchor = Text.Anchor;
            bool oldWrap = Text.WordWrap;
            Color oldColor = GUI.color;
            Text.Anchor = TextAnchor.UpperLeft;
            Text.WordWrap = true;
            Vector2 o = panel.position;
            if (!string.IsNullOrEmpty(title))
            {
                Text.Font = GameFont.Small;
                GUI.color = new Color(TitleColor.r, TitleColor.g, TitleColor.b, alpha);
                Widgets.Label(Shift(titleLocal, o), title);
            }
            if (!string.IsNullOrEmpty(summary))
            {
                Text.Font = GameFont.Tiny;
                GUI.color = new Color(GreyColor.r, GreyColor.g, GreyColor.b, alpha);
                Widgets.Label(Shift(summaryLocal, o), summary);
            }
            if (!string.IsNullOrEmpty(text))
            {
                Text.Font = textSmall ? GameFont.Small : GameFont.Tiny;
                GUI.color = new Color(TextColor.r, TextColor.g, TextColor.b, alpha);
                Widgets.Label(Shift(textLocal, o), text);
            }
            if (!string.IsNullOrEmpty(more))
            {
                Text.Font = GameFont.Tiny;
                GUI.color = new Color(GreyColor.r, GreyColor.g, GreyColor.b, alpha);
                Widgets.Label(Shift(moreLocal, o), more);
            }
            if (Kind == ChoiceKind.Offer && timerLocal.width > 0f)
            {
                Rect bar = Shift(timerLocal, o);
                GUI.color = new Color(1f, 1f, 1f, 0.12f * alpha);
                GUI.DrawTexture(bar, BaseContent.WhiteTex);
                GUI.color = new Color(1f, 1f, 1f, 0.45f * alpha);
                GUI.DrawTexture(new Rect(bar.x, bar.y, bar.width * OfferTimeLeft01, bar.height), BaseContent.WhiteTex);
            }
            GUI.color = oldColor;
            Text.Font = oldFont;
            Text.Anchor = oldAnchor;
            Text.WordWrap = oldWrap;
        }

        static void DrawButton(Rect r, Btn b, float alpha)
        {
            bool over = Mouse.IsOver(r);
            Color f = b.Fill;
            if (over) f = new Color(Mathf.Min(1f, f.r * 1.25f + 0.05f), Mathf.Min(1f, f.g * 1.25f + 0.05f), Mathf.Min(1f, f.b * 1.25f + 0.05f), f.a);
            CreatureRenderer.DrawRounded(RectUtil.Expanded(r, 1f), new Color(1f, 1f, 1f, (over ? 0.45f : 0.22f) * alpha));
            CreatureRenderer.DrawRounded(r, new Color(f.r, f.g, f.b, f.a * alpha));
            Color oldColor = GUI.color;
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = new Color(1f, 1f, 1f, alpha);
            Widgets.Label(r, b.Label);
            GUI.color = oldColor;
        }

        static Rect Shift(Rect local, Vector2 o) => new Rect(local.x + o.x, local.y + o.y, local.width, local.height);
    }
}
