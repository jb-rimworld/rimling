using System.Collections.Generic;

namespace Rimling.Core
{
    // Models and effort levels a CLI offers (ICliService.ListModels). Filled from the CLI itself where it can list
    // them, otherwise from a built-in list. Model/effort ids are passed to the CLI unchanged.
    public sealed class CliModelOptions
    {
        public CliKind Kind;
        public List<string> Models = new List<string>();     // ids, best first; may be empty (free text then)
        public List<string> Efforts = new List<string>();    // e.g. low | medium | high; empty = the CLI has no effort switch
        public string DefaultModel = "";                     // what the CLI uses when the player picks nothing
        public string DefaultEffort = "";
        public bool Live;                                    // true: asked the installed CLI; false: built-in list
        public string Note;                                  // optional plain-language note for the UI (already translated) or null
    }

    // Anthropic-compatible endpoints for CliKind.ClaudeCompatible (Claude Code CLI with ANTHROPIC_BASE_URL /
    // ANTHROPIC_AUTH_TOKEN / ANTHROPIC_MODEL). The Cli module owns the exact values and may correct them; the UI lists
    // Ids in this order. "custom" = the player types the URL (settings.cliCompatBaseUrl).
    public sealed class CliCompatPreset
    {
        public string Id;             // minimax | zai | moonshot | deepseek | custom
        public string BaseUrl;        // "" for custom
        public string DefaultModel;   // "" = let the player choose / the endpoint's default
        public string KeyPageUrl;     // where the player gets a key ("" = unknown)
    }

    public static class CliCompatPresets
    {
        public const string Custom = "custom";

        // Mutable on purpose: the Cli module may replace entries at startup (Init) with verified values.
        public static readonly List<CliCompatPreset> All = new List<CliCompatPreset>
        {
            new CliCompatPreset { Id = "minimax",  BaseUrl = "https://api.minimax.io/anthropic",  DefaultModel = "", KeyPageUrl = "https://platform.minimax.io" },
            new CliCompatPreset { Id = "zai",      BaseUrl = "https://api.z.ai/api/anthropic",    DefaultModel = "", KeyPageUrl = "https://z.ai" },
            new CliCompatPreset { Id = "moonshot", BaseUrl = "https://api.moonshot.ai/anthropic", DefaultModel = "", KeyPageUrl = "https://platform.moonshot.ai" },
            new CliCompatPreset { Id = "deepseek", BaseUrl = "https://api.deepseek.com/anthropic", DefaultModel = "", KeyPageUrl = "https://platform.deepseek.com" },
            new CliCompatPreset { Id = Custom,     BaseUrl = "",                                   DefaultModel = "", KeyPageUrl = "" },
        };

        public static CliCompatPreset Find(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            foreach (var p in All) if (p != null && p.Id == id) return p;
            return null;
        }

        // The base URL to use for the given settings: preset "custom" (or an unknown preset) uses the player's own
        // settings.cliCompatBaseUrl; every other preset uses its own URL.
        public static string EffectiveBaseUrl(RimlingSettings s)
        {
            if (s == null) return "";
            var p = Find(s.cliCompatPreset);
            if (p == null || p.Id == Custom || string.IsNullOrEmpty(p.BaseUrl)) return (s.cliCompatBaseUrl ?? "").Trim();
            return p.BaseUrl;
        }
    }
}
