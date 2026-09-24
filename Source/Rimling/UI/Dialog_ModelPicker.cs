using System;
using System.Collections.Generic;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // Searchable list of OpenRouter models (or voices) plus a free-text field for any id,
    // e.g. a brand-new model slug that is not in the list yet.
    public class Dialog_ModelPicker : Window
    {
        sealed class Row
        {
            public string Id;
            public string Title;
            public string Cost;
            public string Created;
            public string Probe;
            public Color ProbeColor = Color.white;
            public string SearchText;
        }

        readonly string title;
        readonly ModelKind kind;
        readonly bool voices;
        readonly List<string> voiceList;
        readonly Action<string> onPick;
        readonly string current;
        List<Row> rows = new List<Row>();
        readonly List<Row> filtered = new List<Row>();
        string search = "";
        string lastSearch = null;
        string freeText = "";
        Vector2 scroll;
        long builtAt = -2;

        public override Vector2 InitialSize => new Vector2(760f, 640f);

        Dialog_ModelPicker(string title, ModelKind kind, bool voices, List<string> voiceList, string current, Action<string> onPick)
        {
            this.title = title; this.kind = kind; this.voices = voices; this.voiceList = voiceList;
            this.current = current ?? ""; this.onPick = onPick;
            freeText = this.current;
            doCloseX = true;
            doCloseButton = false;
            absorbInputAroundWindow = true;
            closeOnClickedOutside = true;
            closeOnAccept = false;
            forcePause = true;
        }

        public static Dialog_ModelPicker ForModels(string title, ModelKind kind, string current, Action<string> onPick)
            => new Dialog_ModelPicker(title, kind, false, null, current, onPick);

        public static Dialog_ModelPicker ForVoices(string title, List<string> voices, string current, Action<string> onPick)
            => new Dialog_ModelPicker(title, ModelKind.Tts, true, voices != null ? new List<string>(voices) : new List<string>(), current, onPick);

        void BuildRows()
        {
            rows = new List<Row>();
            if (voices)
            {
                foreach (var v in voiceList)
                    if (!string.IsNullOrEmpty(v)) rows.Add(new Row { Id = v, Title = v, SearchText = v.ToLowerInvariant() });
                builtAt = -1;
                return;
            }
            var cat = RimlingServices.Catalog;
            if (cat == null) { builtAt = -1; return; }
            builtAt = cat.LoadedAtUnix;
            IReadOnlyList<ModelInfo> list = null;
            try { list = cat.Models(kind); } catch (Exception e) { UiLog.Warn("picker models", e); }
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                var m = list[i];
                if (m == null || string.IsNullOrEmpty(m.Id)) continue;
                var row = new Row
                {
                    Id = m.Id,
                    Title = string.IsNullOrEmpty(m.Name) ? m.Id : m.Name,
                    Cost = OpenRouterSection.CostPerUse(m, kind),
                    Created = m.CreatedUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(m.CreatedUnix).ToString("yyyy-MM-dd") : "",
                };
                if (m.ProbePassed == true)
                {
                    row.Probe = m.ProbeLatencyMs.HasValue ? T("Rimling.UI.Picker.ProbeOkMs", Mathf.RoundToInt((float)m.ProbeLatencyMs.Value)) : T("Rimling.UI.Picker.ProbeOk");
                    row.ProbeColor = Good;
                }
                else if (m.ProbePassed == false) { row.Probe = T("Rimling.UI.Picker.ProbeFail"); row.ProbeColor = Bad; }
                row.SearchText = (row.Title + " " + row.Id).ToLowerInvariant();
                rows.Add(row);
            }
        }

        void Filter()
        {
            filtered.Clear();
            string q = (search ?? "").Trim().ToLowerInvariant();
            for (int i = 0; i < rows.Count; i++)
                if (q.Length == 0 || rows[i].SearchText.Contains(q)) filtered.Add(rows[i]);
            lastSearch = search;
        }

        void Pick(string id)
        {
            try { onPick?.Invoke(id); } catch (Exception e) { UiLog.Warn("picker pick", e); }
            Close();
        }

        public override void DoWindowContents(Rect inRect)
        {
            var cat = RimlingServices.Catalog;
            if (!voices && cat != null && builtAt != cat.LoadedAtUnix && !cat.Loading) { BuildRows(); lastSearch = null; }
            else if (builtAt == -2) { BuildRows(); lastSearch = null; }
            if (lastSearch != search) Filter();

            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, inRect.width - 30f, 34f), title);
            Text.Font = GameFont.Small;
            float y = 38f;

            // search + refresh
            Widgets.Label(new Rect(0f, y + 4f, 70f, 24f), T("Rimling.UI.Picker.Search"));
            search = Widgets.TextField(new Rect(72f, y, inRect.width - 72f - (voices ? 0f : 170f), 28f), search);
            if (!voices)
            {
                bool loading = cat != null && cat.Loading;
                if (Button(new Rect(inRect.width - 162f, y, 162f, 28f), loading ? T("Rimling.UI.OR.Finding") : T("Rimling.UI.Picker.Refresh"), cat != null && !loading))
                {
                    try { cat.Refresh(false, ok => { builtAt = -3; }); } catch (Exception e) { UiLog.Warn("picker refresh", e); }
                }
            }
            y += 34f;

            // header row
            Text.Font = GameFont.Tiny;
            GUI.color = Grey;
            float wName = inRect.width * (voices ? 0.9f : 0.46f);
            if (!voices)
            {
                Widgets.Label(new Rect(4f, y, wName, 18f), T("Rimling.UI.Picker.ColName"));
                var costHead = new Rect(wName + 8f, y, 170f, 18f);
                Widgets.Label(costHead, T("Rimling.UI.Picker.ColCost"));
                if (kind == ModelKind.Text) TooltipHandler.TipRegion(costHead, T("Rimling.UI.OR.StepsNote"));
                Widgets.Label(new Rect(wName + 182f, y, 90f, 18f), T("Rimling.UI.Picker.ColDate"));
                Widgets.Label(new Rect(wName + 276f, y, inRect.width - wName - 290f, 18f), T("Rimling.UI.Picker.ColTest"));
            }
            GUI.color = Color.white;
            Text.Font = GameFont.Small;
            y += 20f;

            float bottomH = 84f;
            var outRect = new Rect(0f, y, inRect.width, inRect.height - y - bottomH);
            const float rowH = 40f;
            var view = new Rect(0f, 0f, outRect.width - 16f, Mathf.Max(filtered.Count * rowH, outRect.height - 2f));
            Widgets.DrawMenuSection(outRect);
            Widgets.BeginScrollView(outRect, ref scroll, view);
            try
            {
                if (filtered.Count == 0)
                {
                    GUI.color = Grey;
                    Widgets.Label(new Rect(8f, 8f, view.width - 16f, 60f), rows.Count == 0 ? (voices ? T("Rimling.UI.Picker.NoVoices") : T("Rimling.UI.Picker.Empty")) : T("Rimling.UI.Picker.NoMatch"));
                    GUI.color = Color.white;
                }
                for (int i = 0; i < filtered.Count; i++)
                {
                    float ry = i * rowH;
                    if (ry + rowH < scroll.y || ry > scroll.y + outRect.height) continue;
                    var row = filtered[i];
                    var rr = new Rect(0f, ry, view.width, rowH);
                    if (row.Id == current) Widgets.DrawHighlightSelected(rr);
                    else if (i % 2 == 1) Widgets.DrawLightHighlight(rr);
                    Widgets.DrawHighlightIfMouseover(rr);
                    float nameW = voices ? view.width - 12f : wName - 8f;
                    Text.WordWrap = false;
                    Widgets.Label(new Rect(6f, ry + 2f, nameW, 22f), row.Title);
                    if (!voices)
                    {
                        Text.Font = GameFont.Tiny;
                        GUI.color = DimGrey;
                        Widgets.Label(new Rect(6f, ry + 21f, nameW, 18f), row.Id);
                        GUI.color = Color.white;
                        Widgets.Label(new Rect(wName + 8f, ry + 10f, 170f, 20f), row.Cost ?? "");
                        Widgets.Label(new Rect(wName + 182f, ry + 10f, 90f, 20f), row.Created ?? "");
                        if (!string.IsNullOrEmpty(row.Probe)) LabelColored(new Rect(wName + 276f, ry + 10f, view.width - wName - 280f, 20f), row.Probe, row.ProbeColor);
                        Text.Font = GameFont.Small;
                    }
                    Text.WordWrap = true;
                    TooltipHandler.TipRegion(rr, row.Id);
                    if (Widgets.ButtonInvisible(rr)) { Pick(row.Id); break; }
                }
            }
            finally { Widgets.EndScrollView(); }

            // free text
            float by = inRect.height - bottomH + 8f;
            Widgets.Label(new Rect(0f, by, inRect.width, 22f), voices ? T("Rimling.UI.Picker.FreeVoice") : T("Rimling.UI.Picker.FreeModel"));
            by += 24f;
            if (Event.current.type == EventType.KeyDown && (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter)
                && GUI.GetNameOfFocusedControl() == "RimlingPickerFree" && !string.IsNullOrEmpty(freeText?.Trim()))
            {
                Event.current.Use();
                Pick(freeText.Trim());
                return;
            }
            GUI.SetNextControlName("RimlingPickerFree");
            freeText = Widgets.TextField(new Rect(0f, by, inRect.width - 250f, 30f), freeText);
            if (Widgets.ButtonText(new Rect(inRect.width - 244f, by, 120f, 30f), T("Rimling.UI.Picker.Use")) && !string.IsNullOrEmpty(freeText?.Trim())) Pick(freeText.Trim());
            if (Widgets.ButtonText(new Rect(inRect.width - 118f, by, 118f, 30f), T("Rimling.UI.Automatic"))) Pick("");
        }
    }
}
