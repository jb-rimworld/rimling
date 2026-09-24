using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Rimling.Core;

namespace Rimling.Cli
{
    // CliKind.ClaudeCompatible: the installed Claude Code program talking to another provider's
    // Anthropic-compatible endpoint. Everything is set per process through environment variables
    // (ANTHROPIC_BASE_URL / ANTHROPIC_AUTH_TOKEN / ANTHROPIC_MODEL + tier models); the player's
    // ~/.claude settings and login are never written. The key only travels in the child's environment.
    //
    // Presets checked against each provider's own "Claude Code" setup page on 24.09.2026:
    //  - MiniMax   platform.minimax.io/docs/token-plan/claude-code     MiniMax-M3[1m] (all tiers)
    //  - Z.ai GLM  docs.z.ai/devpack/tool/claude                         glm-5.3, haiku tier glm-5.3-flash, API_TIMEOUT_MS=3000000
    //  - Moonshot  platform.kimi.ai/docs/guide/claude-code-kimi          kimi-k3[1m], haiku tier kimi-k2.7-code
    //  - DeepSeek  api-docs.deepseek.com/quick_start/agent_integrations/claude_code
    //                                                                  deepseek-flash[1m] / deepseek-v4-pro, haiku tier deepseek-flash
    // "[1m]" is Claude Code's own marker for the 1M-token context window (as the providers write it).
    // MiniMax was tested live on 24.09.2026 (one turn through Claude Code 2.1.173); the other three are taken from
    // the providers' pages and not tested live (each needs its own paid key).
    public static class CliCompat
    {
        sealed class PresetInfo
        {
            public string Id, BaseUrl, KeyPageUrl, SmallModel;
            public string[] Models;       // best first; [0] = default
            public int TimeoutMs;         // API_TIMEOUT_MS (0 = Claude Code default)
        }

        static readonly PresetInfo[] Known =
        {
            new PresetInfo { Id = "minimax", BaseUrl = "https://api.minimax.io/anthropic", KeyPageUrl = "https://platform.minimax.io/user-center/payment/token-plan",
                             Models = new[] { "MiniMax-M3[1m]", "MiniMax-M3" }, SmallModel = "MiniMax-M3[1m]", TimeoutMs = 3000000 },
            new PresetInfo { Id = "zai", BaseUrl = "https://api.z.ai/api/anthropic", KeyPageUrl = "https://z.ai",
                             Models = new[] { "glm-5.3", "glm-5.3-flash" }, SmallModel = "glm-5.3-flash", TimeoutMs = 3000000 },
            new PresetInfo { Id = "moonshot", BaseUrl = "https://api.moonshot.ai/anthropic", KeyPageUrl = "https://platform.kimi.ai/console/api-keys",
                             Models = new[] { "kimi-k3[1m]", "kimi-k2.7-code" }, SmallModel = "kimi-k2.7-code", TimeoutMs = 3000000 },
            new PresetInfo { Id = "deepseek", BaseUrl = "https://api.deepseek.com/anthropic", KeyPageUrl = "https://platform.deepseek.com/api_keys",
                             Models = new[] { "deepseek-flash[1m]", "deepseek-v4-pro" }, SmallModel = "deepseek-flash", TimeoutMs = 3000000 },
        };

        // Effort levels offered for the compatible mode (sent with Claude Code's --effort; the providers' own guides
        // use CLAUDE_CODE_EFFORT_LEVEL=max for DeepSeek/Kimi). "" = the provider's default.
        public static readonly string[] Efforts = { "low", "medium", "high", "max" };

        // Replaces Core's placeholder presets with the checked values (Init, main thread). Keeps the list order.
        public static void ApplyVerifiedPresets()
        {
            try
            {
                var list = CliCompatPresets.All;
                lock (list)
                {
                    foreach (var k in Known)
                    {
                        var p = CliCompatPresets.Find(k.Id);
                        if (p == null) { p = new CliCompatPreset { Id = k.Id }; list.Insert(Math.Max(0, list.Count - 1), p); }
                        p.BaseUrl = k.BaseUrl;
                        p.DefaultModel = k.Models[0];
                        p.KeyPageUrl = k.KeyPageUrl;
                    }
                    if (CliCompatPresets.Find(CliCompatPresets.Custom) == null)
                        list.Add(new CliCompatPreset { Id = CliCompatPresets.Custom, BaseUrl = "", DefaultModel = "", KeyPageUrl = "" });
                }
            }
            catch (Exception e) { RLog.Exception("cli: compat presets", e); }
        }

        static PresetInfo Info(string id)
        {
            foreach (var k in Known) if (k.Id == id) return k;
            return null;
        }

        public static string PresetId(RimlingSettings s)
        {
            string id = s?.cliCompatPreset;
            if (string.IsNullOrWhiteSpace(id)) return "minimax";
            return id.Trim();
        }

        // Label of a preset for lists ("MiniMax", "Z.ai (GLM)", …, "Other (enter the address)").
        public static string PresetLabel(string presetId)
        {
            string id = string.IsNullOrEmpty(presetId) ? CliCompatPresets.Custom : presetId;
            if (Info(id) == null) id = CliCompatPresets.Custom;
            return CliText.T("Rimling.Cli.Compat.Name." + id);
        }

        // Provider name used inside sentences: the preset's name, or for an own address its host name
        // ("api.example.com"), or "your provider" (German text in the dative: "deinem Anbieter").
        public static string ProviderName(RimlingSettings s)
        {
            string id = PresetId(s);
            if (Info(id) != null) return PresetLabel(id);
            string url = (s?.cliCompatBaseUrl ?? "").Trim();
            if (Uri.TryCreate(url, UriKind.Absolute, out var u) && !string.IsNullOrEmpty(u.Host)) return u.Host;
            return CliText.T("Rimling.Cli.Compat.YourProvider");
        }

        public static string BaseUrl(RimlingSettings s) => CliCompatPresets.EffectiveBaseUrl(s) ?? "";

        public static string Key(RimlingSettings s) => (s?.cliCompatKey ?? "").Trim();

        public static string KeyPageUrl(RimlingSettings s)
        {
            var p = CliCompatPresets.Find(PresetId(s));
            return p?.KeyPageUrl ?? "";
        }

        public static string DefaultModel(RimlingSettings s)
        {
            var i = Info(PresetId(s));
            return i != null ? i.Models[0] : "";
        }

        // Models of the chosen preset, best first (empty for custom: the player types the model).
        public static List<string> Models(RimlingSettings s)
        {
            var i = Info(PresetId(s));
            return i != null ? new List<string>(i.Models) : new List<string>();
        }

        public static bool BaseUrlLooksValid(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp);
        }

        // Ready to run? (address + key present). whyNot is a translated sentence.
        public static bool Configured(RimlingSettings s, out string whyNot)
        {
            whyNot = null;
            string provider = ProviderName(s);
            if (!BaseUrlLooksValid(BaseUrl(s))) { whyNot = CliText.T("Rimling.Cli.Err.CompatNoUrl"); return false; }
            if (Key(s).Length == 0) { whyNot = CliText.T("Rimling.Cli.Err.CompatNoKey", provider); return false; }
            return true;
        }

        // Adds the provider settings to a Claude Code child environment. Never logs values.
        public static void ApplyEnv(IDictionary<string, string> env, RimlingSettings s, string model)
        {
            if (env == null || s == null) return;
            // A stray key or another endpoint inherited from the game's environment (Windows passes everything on)
            // would win over or mix with ours.
            foreach (var k in new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "ANTHROPIC_MODEL",
                                      "ANTHROPIC_SMALL_FAST_MODEL", "ANTHROPIC_DEFAULT_OPUS_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL",
                                      "ANTHROPIC_DEFAULT_HAIKU_MODEL", "ANTHROPIC_DEFAULT_FABLE_MODEL", "CLAUDE_CODE_SUBAGENT_MODEL",
                                      "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_EFFORT_LEVEL" })
                env.Remove(k);

            var info = Info(PresetId(s));
            string main = string.IsNullOrWhiteSpace(model) ? DefaultModel(s) : model.Trim();
            string small = info?.SmallModel;
            if (string.IsNullOrEmpty(small)) small = main;

            env["ANTHROPIC_BASE_URL"] = BaseUrl(s).TrimEnd('/');
            env["ANTHROPIC_AUTH_TOKEN"] = Key(s);
            if (!string.IsNullOrEmpty(main))
            {
                env["ANTHROPIC_MODEL"] = main;
                env["ANTHROPIC_DEFAULT_OPUS_MODEL"] = main;
                env["ANTHROPIC_DEFAULT_SONNET_MODEL"] = main;
                env["ANTHROPIC_DEFAULT_FABLE_MODEL"] = main;
                env["ANTHROPIC_DEFAULT_HAIKU_MODEL"] = small;
                env["ANTHROPIC_SMALL_FAST_MODEL"] = small;
                env["CLAUDE_CODE_SUBAGENT_MODEL"] = small;
            }
            env["API_TIMEOUT_MS"] = (info != null && info.TimeoutMs > 0 ? info.TimeoutMs : 3000000).ToString();
        }

        // Changes of provider/address/key must start a new session. Only a short hash of the key is kept.
        public static string Fingerprint(RimlingSettings s)
        {
            if (s == null) return "";
            return PresetId(s) + "|" + BaseUrl(s) + "|" + Hash(Key(s));
        }

        static string Hash(string v)
        {
            if (string.IsNullOrEmpty(v)) return "";
            try
            {
                using (var sha = SHA256.Create())
                {
                    var h = sha.ComputeHash(Encoding.UTF8.GetBytes(v));
                    var sb = new StringBuilder(16);
                    for (int i = 0; i < 8; i++) sb.Append(h[i].ToString("x2"));
                    return sb.ToString();
                }
            }
            catch (Exception) { return v.Length.ToString(); }
        }
    }
}
