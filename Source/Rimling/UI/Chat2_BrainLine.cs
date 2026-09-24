using System;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // The small "via Claude Code · sonnet" line in the chat header: which brain answers and therefore who bills it.
    // Built from the settings (no backend probing), rebuilt at most once a second or after a language switch.
    internal static class Chat2_BrainLine
    {
        static string line, tip;
        static float nextBuild = -1f;
        static LoadedLanguage builtFor;

        public static void Get(RimlingSettings s, out string lineOut, out string tipOut)
        {
            float now = Time.realtimeSinceStartup;
            var lang = LanguageDatabase.activeLanguage;
            if (line == null || now >= nextBuild || !ReferenceEquals(lang, builtFor))
            {
                try { Build(s); }
                catch (Exception e) { UiLog.Warn("brain line", e); line = ""; tip = null; }
                nextBuild = now + 1f;
                builtFor = lang;
            }
            lineOut = line;
            tipOut = tip;
        }

        static void Build(RimlingSettings s)
        {
            if (s == null || !s.HasChatBackendConfigured())
            {
                line = T("Rimling.UI.C2.BrainNone");
                tip = T("Rimling.UI.C2.BrainTipNone");
                return;
            }
            switch (s.billingPath)
            {
                case BillingPath.Cli: BuildCli(s); return;
                case BillingPath.Custom:
                {
                    string model = Clean(s.customTextModel);
                    string host = Host(s.customTextBaseUrl);
                    string provider = T("Rimling.UI.C2.CustomApi");
                    line = Via(provider, model);
                    tip = T("Rimling.UI.C2.BrainTipCustom", string.IsNullOrEmpty(model) ? T("Rimling.UI.C2.DefaultModel") : model,
                        string.IsNullOrEmpty(host) ? provider : host);
                    return;
                }
                default:
                {
                    string full = Clean(s.orTextModel);
                    line = Via("OpenRouter", ShortModel(full));
                    tip = T("Rimling.UI.C2.BrainTipOpenRouter", string.IsNullOrEmpty(full) ? T("Rimling.UI.C2.DefaultModel") : full);
                    return;
                }
            }
        }

        static void BuildCli(RimlingSettings s)
        {
            var kind = s.cliKind;
            string model = Clean(s.CliModelFor(kind));
            string effort = Clean(s.CliEffortFor(kind));
            if (kind == CliKind.ClaudeCompatible)
            {
                var preset = CliCompatPresets.Find(s.cliCompatPreset);
                if (string.IsNullOrEmpty(model) && preset != null) model = Clean(preset.DefaultModel);
                string providerName = CompatProviderName(s, preset);
                string shown = T("Rimling.UI.C2.CompatName", providerName);
                line = Via(shown, Detail(model, effort));
                tip = T("Rimling.UI.C2.BrainTipCompat", providerName, Detail(model, effort, true));
                return;
            }
            string program = CliName(kind);
            line = Via(program, Detail(model, effort));
            tip = T("Rimling.UI.C2.BrainTipCli", program, Detail(model, effort, true), Subscription(kind));
        }

        // Whose account pays for a CLI (UiUtil.SubscriptionName only knows the three round-1 programs).
        static string Subscription(CliKind k) => k == CliKind.QwenCode ? T("Rimling.UI.C2.SubQwen") : SubscriptionName(k);

        // Footer line of the chat for the CLI path ("Runs on your ChatGPT subscription", "Billed by MiniMax ...").
        public static string CliCostLine(RimlingSettings s)
        {
            if (s == null) return "";
            if (s.cliKind == CliKind.ClaudeCompatible)
                return T("Rimling.UI.C2.CostCompat", CompatProviderName(s, CliCompatPresets.Find(s.cliCompatPreset)));
            return T("Rimling.UI.Chat.CostCli", Subscription(s.cliKind));
        }

        static string Via(string provider, string detail) =>
            string.IsNullOrEmpty(detail) ? T("Rimling.UI.C2.BrainViaNoModel", provider) : T("Rimling.UI.C2.BrainVia", provider, detail);

        // "sonnet · high"; an empty model is the CLI's own default ("standard model" in tooltips, left out in the line).
        static string Detail(string model, string effort, bool forTip = false)
        {
            string m = string.IsNullOrEmpty(model) ? (forTip || !string.IsNullOrEmpty(effort) ? T("Rimling.UI.C2.DefaultModel") : "") : model;
            if (string.IsNullOrEmpty(effort)) return m;
            return m + " · " + effort;
        }

        // Program names come from the Cli module's keys; the kinds added in round 2 fall back to our own names.
        static string CliName(CliKind k)
        {
            string key = "Rimling.Cli.Name." + k;
            if (HasKey(key)) return CliProgramName(k);
            string own = "Rimling.UI.C2.CliName." + k;
            return HasKey(own) ? T(own) : k.ToString();
        }

        static string CompatProviderName(RimlingSettings s, CliCompatPreset preset)
        {
            string id = preset?.Id ?? (s.cliCompatPreset ?? "");
            if (id == CliCompatPresets.Custom || preset == null)
            {
                string host = Host(CliCompatPresets.EffectiveBaseUrl(s));
                return string.IsNullOrEmpty(host) ? T("Rimling.UI.C2.Provider.custom") : host;
            }
            string key = "Rimling.UI.C2.Provider." + id;
            return HasKey(key) ? T(key) : SafeText(id);
        }

        static bool HasKey(string key)
        {
            try
            {
                if (key.CanTranslate()) return true;
                var def = LanguageDatabase.defaultLanguage;
                return def != null && def.HaveTextForKey(key);
            }
            catch { return false; }
        }

        // "deepseek/deepseek-v4-flash" → "deepseek-v4-flash" (the full id stays in the tooltip).
        static string ShortModel(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            int slash = id.LastIndexOf('/');
            return slash >= 0 && slash < id.Length - 1 ? id.Substring(slash + 1) : id;
        }

        static string Host(string url)
        {
            url = (url ?? "").Trim();
            if (url.Length == 0) return "";
            try { return SafeText(new Uri(url).Host); } catch { return ""; }
        }

        // Model ids and URLs are typed by the player: never Unity markup, never a second line.
        static string Clean(string v) => SafeText((v ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim());
    }
}
