using System;
using System.Collections.Generic;
using Rimling.Core;
using Rimling.Llm;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // "Run it on my computer (free)": the card for the local route (Ollama / LM Studio) on the setup assistant's path
    // step and the Connection tab, and the provider presets on the Custom tab. The local search only happens while
    // one of these is on screen (LocalAiProbe.Touch).
    public static class LocalAiCard
    {
        public const string OllamaUrl = "https://ollama.com/download";
        public const string LmStudioUrl = "https://lmstudio.ai";

        static bool IsLocal(string url) => (url ?? "").Contains("127.0.0.1") || (url ?? "").Contains("localhost");

        public static void Draw(Listing_Standard l, RimlingSettings s)
        {
            LocalAiProbe.Touch();
            var found = LocalAiProbe.Found;
            string title = T("Rimling.Up.Local.Title");
            string desc = Describe(found);
            float w = l.ColumnWidth;
            float h = Mathf.Max(CardHeight(title, desc, w) + 8f, 84f);
            var r = l.GetRect(h);
            bool selected = s.billingPath == BillingPath.Custom && IsLocal(s.customTextBaseUrl);
            if (Card(r, title, desc, selected)) OnClick(s, found);

            var br = l.GetRect(26f);
            float x = br.x;
            if (Button(new Rect(x, br.y, 150f, 24f), LocalAiProbe.Probing ? T("Rimling.Up.Local.Looking") : T("Rimling.Up.Local.LookAgain"), !LocalAiProbe.Probing))
                LocalAiProbe.Touch(true);
            x += 158f;
            if (found.Count == 0)
            {
                if (Widgets.ButtonText(new Rect(x, br.y, 150f, 24f), T("Rimling.Up.Local.GetOllama"), false)) OpenUrl(OllamaUrl);
                x += 158f;
                if (Widgets.ButtonText(new Rect(x, br.y, 150f, 24f), T("Rimling.Up.Local.GetLmStudio"), false)) OpenUrl(LmStudioUrl);
            }
            l.Gap(4f);
        }

        static string Describe(List<LocalAiFinding> found)
        {
            if (found.Count == 0)
                return T(LocalAiProbe.EverProbed ? "Rimling.Up.Local.DescNone" : "Rimling.Up.Local.DescLooking");
            var parts = new List<string>();
            foreach (var f in found)
                parts.Add(f.Models.Count == 0
                    ? T("Rimling.Up.Local.FoundNoModel", f.Name)
                    : T("Rimling.Up.Local.FoundModels", f.Name, SafeText(string.Join(", ", f.Models.GetRange(0, Math.Min(3, f.Models.Count))) + (f.Models.Count > 3 ? ", ..." : ""))));
            return string.Join("  ", parts) + "  " + T("Rimling.Up.Local.DescFound");
        }

        static void OnClick(RimlingSettings s, List<LocalAiFinding> found)
        {
            var options = new List<FloatMenuOption>();
            foreach (var f in found)
                foreach (var m in f.Models)
                {
                    var ff = f; string mm = m;
                    options.Add(new FloatMenuOption(f.Name + ": " + SafeText(m), () => Apply(s, ff, mm)));
                }
            if (options.Count == 0) { LocalAiProbe.Touch(true); return; }
            if (options.Count == 1) { options[0].action(); return; }
            Find.WindowStack.Add(new FloatMenu(options));
        }

        static void Apply(RimlingSettings s, LocalAiFinding f, string model)
        {
            LocalAiProbe.Use(s, f, model);
            SettingsApplier.MarkApi();
            SettingsApplier.MarkCli();
            SettingsApplier.Flush(true);
            ClearFieldBuffers();
        }
    }

    // Presets for the own-provider fields: they fill in the address (and, for a server on this computer, the model
    // that was found there). The key and a hosted provider's model name stay the player's own.
    public static class CustomPresets
    {
        sealed class Preset { public string Id, Url; public bool Local; }
        static readonly Preset[] All =
        {
            new Preset { Id = "ollama", Url = "http://127.0.0.1:11434/v1", Local = true },
            new Preset { Id = "lmstudio", Url = "http://127.0.0.1:1234/v1", Local = true },
            new Preset { Id = "openai", Url = "https://api.openai.com/v1" },
            new Preset { Id = "deepseek", Url = "https://api.deepseek.com/v1" },
            new Preset { Id = "groq", Url = "https://api.groq.com/openai/v1" },
            new Preset { Id = "mistral", Url = "https://api.mistral.ai/v1" }
        };

        public static void DrawRow(Listing_Standard l, RimlingSettings s)
        {
            LocalAiProbe.Touch();
            var r = l.GetRect(30f);
            if (Widgets.ButtonText(new Rect(r.x, r.y, 220f, 28f), T("Rimling.Up.Preset.Button")))
            {
                var options = new List<FloatMenuOption>();
                foreach (var p in All)
                {
                    var pp = p;
                    options.Add(new FloatMenuOption(T("Rimling.Up.Preset." + p.Id), () => Apply(s, pp)));
                }
                Find.WindowStack.Add(new FloatMenu(options));
            }
            var old = Text.Font;
            Text.Font = GameFont.Tiny;
            LabelColored(new Rect(r.x + 228f, r.y, r.width - 228f, 30f), T("Rimling.Up.Preset.Note"), Grey);
            Text.Font = old;
        }

        static void Apply(RimlingSettings s, Preset p)
        {
            s.customTextBaseUrl = p.Url;
            if (p.Local)
            {
                LocalAiProbe.LowerLimitsIfDefault(s);
                foreach (var f in LocalAiProbe.Found)
                    if (f.BaseUrl == p.Url && f.Models.Count > 0) { s.customTextModel = f.Models[0]; break; }
            }
            SettingsApplier.MarkApi();
            ClearFieldBuffers();
        }
    }
}
