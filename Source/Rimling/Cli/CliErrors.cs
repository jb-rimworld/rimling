using System;
using Rimling.Core;

namespace Rimling.Cli
{
    // Maps raw CLI/provider error text to a short, plain-language (translated) message.
    public static class CliErrors
    {
        public static string Friendly(CliKind kind, string raw, string model)
        {
            string name = CliKinds.DisplayName(kind);
            string low = (raw ?? "").ToLowerInvariant();
            if (kind == CliKind.ClaudeCompatible)
            {
                // Another provider's endpoint: "not signed in" means the key (or address) was not accepted.
                string provider = CliCompat.ProviderName(RimlingMod.Settings);
                if (IsLimit(low)) return WithRetryHint(CliText.T("Rimling.Cli.Err.CompatLimit", provider), raw);
                if (IsModel(low)) return CliText.T("Rimling.Cli.Err.CompatModel", provider, model ?? "?");
                if (IsAuth(low) || low.Contains(" 403") || low.Contains("forbidden")) return CliText.T("Rimling.Cli.Err.CompatKey", provider);
                return CliText.T("Rimling.Cli.Err.Failed", name, Short(raw));
            }
            if (IsLimit(low)) return WithRetryHint(CliText.T("Rimling.Cli.Err.Limit", name), raw);
            if (IsModel(low)) return CliText.T("Rimling.Cli.Err.Model", name, model ?? "?");
            // Qwen Code: no provider chosen yet ("no auth type selected", missing API key, …).
            if (kind == CliKind.QwenCode && (IsAuth(low) || low.Contains("auth type") || low.Contains("api key") || low.Contains("api_key")))
                return CliText.T("Rimling.Cli.Err.QwenNotSetUp", name);
            if (IsAuth(low)) return CliText.T("Rimling.Cli.Err.NotSignedIn", name);
            return CliText.T("Rimling.Cli.Err.Failed", name, Short(raw));
        }

        // The provider's own "try again at/in …" phrase stays next to the translated limit message: the player sees when
        // the plan resets, and the autopilot backoff (AutopilotBackoff) reads it from the turn's error.
        static string WithRetryHint(string friendly, string raw)
        {
            string hint = null;
            try { hint = AutopilotBackoff.HintPhrase(raw, DateTime.UtcNow, AutopilotBackoff.LocalZone()); } catch (Exception) { }
            return string.IsNullOrEmpty(hint) ? friendly : friendly + " (" + RedactAll(hint) + ")";
        }

        // RLog.Redact plus the Claude-compatible provider key (a Cli-only secret Core does not know about yet).
        public static string RedactAll(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            try
            {
                string key = RimlingMod.Settings?.cliCompatKey?.Trim();
                if (!string.IsNullOrEmpty(key) && key.Length >= 6) s = s.Replace(key, "…");
            }
            catch (Exception) { }
            return RLog.Redact(s);
        }

        public static bool IsLimit(string low) =>
            low.Contains("usage limit") || low.Contains("rate limit") || low.Contains("rate_limit") || low.Contains("quota")
            || low.Contains("limit reached") || low.Contains("limit exceeded") || low.Contains("usagelimit")
            || low.Contains("too many requests") || low.Contains(" 429") || low.Contains("resource_exhausted") || low.Contains("out of credits");

        public static bool IsModel(string low) =>
            low.Contains("model") && (low.Contains("not found") || low.Contains("not_found") || low.Contains("does not exist")
            || low.Contains("not available") || low.Contains("unavailable") || low.Contains("invalid model") || low.Contains("unknown model")
            || low.Contains("not supported") || low.Contains("unsupported") || low.Contains("no access"));

        public static bool IsAuth(string low) =>
            low.Contains("not logged in") || low.Contains("please log in") || low.Contains("/login") || low.Contains("log in again")
            || low.Contains("not signed in") || low.Contains("sign in") || low.Contains("unauthorized") || low.Contains(" 401")
            || low.Contains("authentication") || low.Contains("invalid api key") || low.Contains("oauth token") || low.Contains("credentials")
            || low.Contains("token has expired") || low.Contains("token expired");

        public static string Short(string s, int max = 220)
        {
            s = RedactAll((s ?? "").Replace("\r", " ").Replace("\n", " ").Trim());
            return s.Length > max ? s.Substring(0, max) + "…" : s;
        }
    }
}
